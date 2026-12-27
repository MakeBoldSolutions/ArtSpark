using System.Buffers.Binary;
using ArtSpark.Web.Options;
using ArtSpark.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace ArtSpark.Tests.Services;

public sealed class ProfilePhotoServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"artspark-photos-{Guid.NewGuid():N}");
    private readonly ProfilePhotoService _service;

    public ProfilePhotoServiceTests() => _service = new ProfilePhotoService(
        Microsoft.Extensions.Options.Options.Create(new FileUploadOptions { ProfilePhotoPath = _folder }),
        NullLogger<ProfilePhotoService>.Instance);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Encode(SKEncodedImageFormat format = SKEncodedImageFormat.Webp, int width = 400, int height = 300, bool lossless = false)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
        {
            canvas.Clear(SKColors.Red);
            canvas.DrawRect(width / 2f, 0, width / 2f, height, paint);
        }
        if (!lossless)
        {
            using var image = SKImage.FromBitmap(bitmap);
            return image.Encode(format, 85)!.ToArray();
        }
        using var pixels = bitmap.PeekPixels();
        return pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75))!.ToArray();
    }

    // The start of a TIFF file, the format behind most of the holes in the previous image library
    private static byte[] Tiff() => [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, .. new byte[500]];

    private static IFormFile Upload(byte[] bytes, string type = "image/webp") =>
        new FormFile(new MemoryStream(bytes), 0, bytes.Length, "photo", "photo.webp")
        {
            Headers = new HeaderDictionary(),
            ContentType = type
        };

    private string[] StoredFiles() => Directory.GetFiles(_folder).Select(path => Path.GetFileName(path)!).ToArray();

    // Adds a chunk to a simple WebP file, which turns it into an extended (VP8X) one
    private static byte[] WithChunk(byte[] webp, string name, byte flag, byte[] content, int width = 400, int height = 300)
    {
        using var stream = new MemoryStream();
        void Chunk(string id, byte[] data)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, data.Length);
            stream.Write(System.Text.Encoding.ASCII.GetBytes(id));
            stream.Write(size);
            stream.Write(data);
            if (data.Length % 2 == 1) stream.WriteByte(0);
        }
        stream.Write(webp.AsSpan(0, 12));
        Chunk("VP8X", [flag, 0, 0, 0, (byte)(width - 1), (byte)((width - 1) >> 8), 0, (byte)(height - 1), (byte)((height - 1) >> 8), 0]);
        Chunk(name, content);
        stream.Write(webp.AsSpan(12));
        var result = stream.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoresWebpPhotoAndThumbnails(bool lossless)
    {
        var result = await _service.UploadPhotoAsync(Upload(Encode(lossless: lossless)), "user");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(4, StoredFiles().Length);
        foreach (var (name, size) in new[] { (result.Thumbnail64, 64), (result.Thumbnail128, 128), (result.Thumbnail256, 256) })
        {
            using var codec = SKCodec.Create(Path.Combine(_folder, name!));
            Assert.Equal((size, size), (codec.Info.Width, codec.Info.Height));
            Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);

            // Cropped from the middle: red on the left, blue on the right
            using var thumbnail = SKBitmap.Decode(codec);
            var (left, right) = (thumbnail.GetPixel(size / 8, size / 2), thumbnail.GetPixel(size * 7 / 8, size / 2));
            Assert.True(left.Red > 200 && left.Blue < 60, $"left {left}");
            Assert.True(right.Blue > 200 && right.Red < 60, $"right {right}");
        }
    }

    public static TheoryData<string, byte[]> OtherFormats => new()
    {
        { "tiff", Tiff() },
        { "jpeg", Encode(SKEncodedImageFormat.Jpeg) },
        { "png", Encode(SKEncodedImageFormat.Png) },
        { "gif", [.. "GIF89a"u8, .. new byte[500]] },
        { "text", new byte[500] }
    };

    [Theory]
    [MemberData(nameof(OtherFormats))]
    public async Task RejectsOtherFormatsNamedWebp(string format, byte[] bytes)
    {
        var result = await _service.UploadPhotoAsync(Upload(bytes), "user");

        Assert.False(result.Success, format);
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task RejectsTiffInsideWebpHeader()
    {
        var bytes = Encode()[..20].Concat(Tiff()).ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);

        Assert.False((await _service.UploadPhotoAsync(Upload(bytes), "user")).Success);
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task RejectsOtherContentType() =>
        Assert.NotNull(await _service.ValidatePhotoAsync(Upload(Encode(), "image/jpeg")));

    [Theory]
    [InlineData(256, 256, true)]
    [InlineData(2048, 2048, true)]
    [InlineData(255, 400, false)]
    [InlineData(400, 255, false)]
    [InlineData(2049, 400, false)]
    [InlineData(400, 2049, false)]
    public async Task LimitsDimensions(int width, int height, bool accepted) =>
        Assert.Equal(accepted, await _service.ValidatePhotoAsync(Upload(Encode(width: width, height: height))) == null);

    [Fact]
    public async Task RejectsLargeFile() =>
        Assert.Contains("1 MB", await _service.ValidatePhotoAsync(Upload(new byte[ProfilePhotoService.MaxFileSize + 1])));

    [Fact]
    public async Task RejectsAnimation() =>
        Assert.NotNull(await _service.ValidatePhotoAsync(Upload(WithChunk(Encode(), "ANIM", 0x02, new byte[6]))));

    [Fact]
    public async Task RejectsExtraBytes() =>
        Assert.NotNull(await _service.ValidatePhotoAsync(Upload([.. Encode(), 1, 2])));

    [Theory]
    [InlineData("ICCP", 0x20)]
    [InlineData("EXIF", 0x08)]
    [InlineData("XMP ", 0x04)]
    public async Task IgnoresMetadataAndDoesNotStoreIt(string chunk, byte flag)
    {
        var marker = System.Text.Encoding.ASCII.GetBytes("not a real profile, must not be read or kept");
        var result = await _service.UploadPhotoAsync(Upload(WithChunk(Encode(), chunk, flag, marker)), "user");

        Assert.True(result.Success, result.ErrorMessage);
        foreach (var name in StoredFiles())
        {
            Assert.True(File.ReadAllBytes(Path.Combine(_folder, name)).AsSpan().IndexOf("must not be"u8) < 0);
        }
    }

    [Fact]
    public async Task ReplacesOldPhotoOnlyWhenNewOneIsStored()
    {
        var first = await _service.UploadPhotoAsync(Upload(Encode()), "user");
        var other = await _service.UploadPhotoAsync(Upload(Encode()), "other");

        var damaged = Encode();
        damaged.AsSpan(30).Fill(0xFF);
        await _service.UploadPhotoAsync(Upload(Encode(SKEncodedImageFormat.Png)), "user");
        await _service.UploadPhotoAsync(Upload(damaged[..^10]), "user");
        Assert.Contains(first.FileName, StoredFiles());
        Assert.Equal(8, StoredFiles().Length);

        var second = await _service.UploadPhotoAsync(Upload(Encode()), "user");
        Assert.DoesNotContain(first.FileName, StoredFiles());
        Assert.Contains(second.FileName, StoredFiles());
        Assert.Contains(other.FileName, StoredFiles());
        Assert.Equal(8, StoredFiles().Length);
    }

    // Damaged files must be refused or read, never crash or leave files behind
    [Fact]
    public async Task SurvivesDamagedFiles()
    {
        var random = new Random(1);
        var sources = new[] { Encode(), Encode(lossless: true) };
        for (var i = 0; i < 200; i++)
        {
            var bytes = (byte[])sources[i % 2].Clone();
            for (var change = 0; change < 5; change++) bytes[random.Next(20, bytes.Length)] = (byte)random.Next(256);
            var result = await _service.UploadPhotoAsync(Upload(bytes), $"u{i}");
            Assert.Equal(result.Success ? 4 : 0, Directory.GetFiles(_folder, $"u{i}_*").Length);
        }
    }
}
