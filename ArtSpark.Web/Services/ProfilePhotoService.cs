using System.Buffers.Binary;
using ArtSpark.Web.Options;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace ArtSpark.Web.Services;

/// <summary>
/// Stores profile photos. Anyone can register and upload one, and SkiaSharp reads images in native code, so
/// it only ever sees a small WebP file that has been checked and stripped of metadata here. These limits are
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

    private const int Quality = 85;

    // Limit how much memory and processor time uploads can use at once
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
            var (webp, error) = await ReadPhotoAsync(file, cancellationToken);
            if (webp == null)
            {
                _logger.LogWarning("Profile photo rejected for user {UserId}: {Reason} Size: {Size}", userId, error, file.Length);
                return new ProfilePhotoUploadResult { Success = false, ErrorMessage = error };
            }

            await Decoding.WaitAsync(cancellationToken);
            try
            {
                using var image = Decode(webp);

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

    public async Task<string?> ValidatePhotoAsync(IFormFile file, CancellationToken cancellationToken = default) =>
        (await ReadPhotoAsync(file, cancellationToken)).Error;

    // Returns the photo without its metadata, or why it is not accepted
    private static async Task<(byte[]? Webp, string? Error)> ReadPhotoAsync(IFormFile file, CancellationToken cancellationToken)
    {
        const string notWebp = "Please choose a WebP image that is not animated.";

        if (file.Length > MaxFileSize)
            return (null, "The photo must be 1 MB or smaller.");
        if (!string.Equals(file.ContentType, AllowedImageType, StringComparison.OrdinalIgnoreCase))
            return (null, notWebp);

        var bytes = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(bytes, cancellationToken);
        }

        var webp = KeepPictureOnly(bytes);
        if (webp == null)
            return (null, notWebp);

        // Reads only the header, so a huge picture is refused before it takes any memory
        using var data = SKData.CreateCopy(webp);
        using var codec = SKCodec.Create(data);
        if (codec?.EncodedFormat != SKEncodedImageFormat.Webp)
            return (null, notWebp);
        if (Math.Min(codec.Info.Width, codec.Info.Height) < MinDimension || Math.Max(codec.Info.Width, codec.Info.Height) > MaxDimension)
            return (null, $"The photo must be between {MinDimension} and {MaxDimension} pixels wide and high.");
        return (webp, null);
    }

    /// <summary>
    /// Copies a still WebP file without colour profile, EXIF, XMP and unknown chunks. Returns null if the file
    /// is anything else, animated, or not exactly as long as it says.
    /// </summary>
    private static byte[]? KeepPictureOnly(ReadOnlySpan<byte> file)
    {
        const byte hasAlpha = 0x10;
        const byte animated = 0x02;

        if (file.Length < 20 || !file[..4].SequenceEqual("RIFF"u8) || !file[8..12].SequenceEqual("WEBP"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) + 8L != file.Length)
            return null;

        using var kept = new MemoryStream(file.Length);
        kept.Write(file[..12]);
        var pictures = 0;
        for (var rest = file[12..]; rest.Length > 0;)
        {
            if (rest.Length < 8)
                return null;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]);
            var total = 8L + size + (size & 1);
            if (total > rest.Length)
                return null;

            var chunk = rest[..(int)total];
            var name = chunk[..4];
            if (name.SequenceEqual("VP8X"u8))
            {
                if (size != 10 || kept.Length != 12 || (chunk[8] & animated) != 0)
                    return null;
                var header = chunk.ToArray();
                header[8] &= hasAlpha;
                kept.Write(header);
            }
            else if (name.SequenceEqual("VP8 "u8) || name.SequenceEqual("VP8L"u8))
            {
                pictures++;
                kept.Write(chunk);
            }
            else if (name.SequenceEqual("ALPH"u8))
            {
                kept.Write(chunk);
            }
            else if (name.SequenceEqual("ANIM"u8) || name.SequenceEqual("ANMF"u8))
            {
                return null;
            }
            rest = rest[(int)total..];
        }
        if (pictures != 1)
            return null;

        var result = kept.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        return result;
    }

    private static SKImage Decode(byte[] webp)
    {
        using var data = SKData.CreateCopy(webp);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("The image could not be opened.");
        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var result = codec.GetPixels(bitmap.Info, bitmap.GetPixels());
        if (result != SKCodecResult.Success)
            throw new InvalidDataException($"The image could not be read: {result}.");
        return SKImage.FromBitmap(bitmap);
    }

    // The largest square in the middle, scaled down
    private async Task<string> SaveThumbnailAsync(SKImage source, int size, string baseFileName, CancellationToken cancellationToken)
    {
        var side = Math.Min(source.Width, source.Height);
        var square = SKRect.Create((source.Width - side) / 2f, (source.Height - side) / 2f, side, side);
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawImage(source, square, SKRect.Create(size, size), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var thumbnail = surface.Snapshot();
        return await SaveAsync(thumbnail, $"{baseFileName}_{size}x{size}", cancellationToken);
    }

    private async Task<string> SaveAsync(SKImage image, string name, CancellationToken cancellationToken)
    {
        var fileName = $"{name}.webp";
        using var data = image.Encode(SKEncodedImageFormat.Webp, Quality) ?? throw new InvalidDataException("The image could not be saved.");
        await File.WriteAllBytesAsync(Path.Combine(_uploadPath, fileName), data.ToArray(), cancellationToken);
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
