using System.Buffers.Binary;
using ArtSpark.Web.Options;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using ImageSharpImage = SixLabors.ImageSharp.Image;

namespace ArtSpark.Web.Services;

/// <summary>
/// Stores profile photos. ImageSharp stays on 3.1.12, the last version that builds without a paid licence,
/// and that version has known security holes in formats other than WebP and in colour profiles. So only WebP
/// can be opened here, whatever the browser says the file is, and metadata is never read. These limits are
/// deliberately not settings.
/// </summary>
public class ProfilePhotoService : IProfilePhotoService
{
    public const string AllowedImageType = "image/webp";
    public const int MaxFileSize = 1024 * 1024;
    public const int MinDimension = 256;
    public const int MaxDimension = 2048;

    /// <summary>Room for the photo and the other fields of the form.</summary>
    public const int MaxRequestSize = 2 * MaxFileSize;

    private static readonly DecoderOptions WebpOnly = new()
    {
        Configuration = new Configuration(new WebpConfigurationModule())
        {
            MemoryAllocator = MemoryAllocator.Create(new MemoryAllocatorOptions { AllocationLimitMegabytes = 64 })
        },
        MaxFrames = 1,
        SkipMetadata = true
    };

    private static readonly WebpEncoder Encoder = new() { Quality = 85, SkipMetadata = true };

    // Anyone can register, so limit how much memory and processor time uploads can use at once
    private static readonly SemaphoreSlim Decoding = new(2);

    private readonly ILogger<ProfilePhotoService> _logger;
    private readonly string _uploadPath;

    public ProfilePhotoService(
        IOptions<FileUploadOptions> options,
        ILogger<ProfilePhotoService> logger)
    {
        _logger = logger;
        _uploadPath = Path.GetFullPath(options.Value.ProfilePhotoPath);

        if (!Directory.Exists(_uploadPath))
        {
            Directory.CreateDirectory(_uploadPath);
            _logger.LogInformation("Created profile photo upload directory at {Path}", _uploadPath);
        }
    }

    public async Task<ProfilePhotoUploadResult> UploadPhotoAsync(
        IFormFile file,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var baseFileName = $"{userId}_{Guid.NewGuid()}";
        try
        {
            var error = await ValidatePhotoAsync(file, cancellationToken);
            if (error != null)
            {
                _logger.LogWarning("Profile photo rejected for user {UserId}: {Reason} Size: {Size}", userId, error, file.Length);
                return new ProfilePhotoUploadResult { Success = false, ErrorMessage = error };
            }

            await Decoding.WaitAsync(cancellationToken);
            try
            {
                await using var stream = file.OpenReadStream();
                using var image = await ImageSharpImage.LoadAsync<Rgba32>(WebpOnly, stream, cancellationToken);

                // Every stored file is written again from the pixels, so nothing else in the upload survives
                var original = await SaveAsync(image, baseFileName, cancellationToken);
                var thumbnail64 = await SaveThumbnailAsync(image, 64, baseFileName, cancellationToken);
                var thumbnail128 = await SaveThumbnailAsync(image, 128, baseFileName, cancellationToken);
                var thumbnail256 = await SaveThumbnailAsync(image, 256, baseFileName, cancellationToken);

                // The previous photo goes only after the new one is safely stored
                DeleteFiles(userId, name => !name.StartsWith(baseFileName, StringComparison.Ordinal));

                _logger.LogInformation("Profile photo stored for user {UserId}: {FileName}", userId, original);
                return new ProfilePhotoUploadResult
                {
                    Success = true,
                    FileName = original,
                    Thumbnail64 = thumbnail64,
                    Thumbnail128 = thumbnail128,
                    Thumbnail256 = thumbnail256
                };
            }
            finally
            {
                Decoding.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error uploading profile photo for user {UserId}", userId);
            DeleteFiles(userId, name => name.StartsWith(baseFileName, StringComparison.Ordinal));
            return new ProfilePhotoUploadResult
            {
                Success = false,
                ErrorMessage = "The photo could not be read. Please try another WebP image."
            };
        }
    }

    public Task<bool> DeletePhotoAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(DeleteFiles(userId, _ => true));

    public string? GetPhotoUrl(string? fileName, int? size = null)
    {
        if (string.IsNullOrEmpty(fileName))
            return null;

        if (size.HasValue)
        {
            var baseName = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            fileName = $"{baseName}_{size}x{size}{extension}";
        }

        return $"/uploads/profiles/{fileName}";
    }

    public async Task<string?> ValidatePhotoAsync(IFormFile file, CancellationToken cancellationToken = default)
    {
        const string notWebp = "Please choose a WebP image that is not animated.";

        if (file.Length > MaxFileSize)
            return "The photo must be 1 MB or smaller.";
        if (!string.Equals(file.ContentType, AllowedImageType, StringComparison.OrdinalIgnoreCase))
            return notWebp;

        try
        {
            // Look at the bytes before ImageSharp does
            await using var stream = file.OpenReadStream();
            var header = new byte[21];
            if (await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken) < header.Length
                || !IsStillWebp(header, file.Length))
                return notWebp;

            stream.Position = 0;
            var info = await ImageSharpImage.IdentifyAsync(WebpOnly, stream, cancellationToken);
            if (Math.Min(info.Width, info.Height) < MinDimension || Math.Max(info.Width, info.Height) > MaxDimension)
                return $"The photo must be between {MinDimension} and {MaxDimension} pixels wide and high.";
            return null;
        }
        catch (Exception ex) when (ex is ImageFormatException or InvalidMemoryOperationException or ArgumentException
            or IndexOutOfRangeException or IOException)
        {
            return notWebp;
        }
    }

    // RIFF <size> WEBP <first chunk>. An extended file (VP8X) marks animation in its flags.
    private static bool IsStillWebp(ReadOnlySpan<byte> header, long length)
    {
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WEBP"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8L != length)
            return false;

        var chunk = header[12..16];
        const byte animated = 0x02;
        return chunk.SequenceEqual("VP8 "u8) || chunk.SequenceEqual("VP8L"u8)
            || (chunk.SequenceEqual("VP8X"u8) && (header[20] & animated) == 0);
    }

    private async Task<string> SaveThumbnailAsync(Image<Rgba32> source, int size, string baseFileName, CancellationToken cancellationToken)
    {
        using var thumbnail = source.Clone(x => x.Resize(new ResizeOptions
        {
            Size = new Size(size, size),
            Mode = ResizeMode.Crop,
            Position = AnchorPositionMode.Center
        }));
        return await SaveAsync(thumbnail, $"{baseFileName}_{size}x{size}", cancellationToken);
    }

    private async Task<string> SaveAsync(ImageSharpImage image, string name, CancellationToken cancellationToken)
    {
        var fileName = $"{name}.webp";
        await image.SaveAsync(Path.Combine(_uploadPath, fileName), Encoder, cancellationToken);
        return fileName;
    }

    private bool DeleteFiles(string userId, Func<string, bool> match)
    {
        try
        {
            foreach (var path in Directory.GetFiles(_uploadPath, $"{userId}_*").Where(path => match(Path.GetFileName(path))))
            {
                File.Delete(path);
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting profile photos for user {UserId}", userId);
            return false;
        }
    }
}
