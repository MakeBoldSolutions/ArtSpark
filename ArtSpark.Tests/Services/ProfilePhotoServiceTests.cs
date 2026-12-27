using System.Buffers.Binary;
using ArtSpark.Web.Options;
using ArtSpark.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace ArtSpark.Tests.Services;

public sealed class ProfilePhotoServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"artspark-photos-{Guid.NewGuid():N}");
    private readonly ProfilePhotoService _service;

    public ProfilePhotoServiceTests() => _service = new ProfilePhotoService(
        Microsoft.Extensions.Options.Options.Create(new FileUploadOptions { ProfilePhotoPath = _folder }),
        NullLogger<ProfilePhotoService>.Instance);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Encode(IImageEncoder encoder, int width = 400, int height = 300, int frames = 1)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(200, 30, 60));
        for (var i = 1; i < frames; i++)
        {
            using var frame = new Image<Rgba32>(width, height, new Rgba32((byte)(i * 40), 90, 10));
            image.Frames.AddFrame(frame.Frames.RootFrame);
        }
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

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
    [InlineData(WebpFileFormatType.Lossy)]
    [InlineData(WebpFileFormatType.Lossless)]
    public async Task StoresWebpPhotoAndThumbnails(WebpFileFormatType kind)
    {
        var result = await _service.UploadPhotoAsync(Upload(Encode(new WebpEncoder { FileFormat = kind })), "user");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(4, StoredFiles().Length);
        foreach (var (name, size) in new[] { (result.Thumbnail64, 64), (result.Thumbnail128, 128), (result.Thumbnail256, 256) })
        {
            var info = Image.Identify(Path.Combine(_folder, name!));
            Assert.Equal((size, size), (info.Width, info.Height));
            Assert.IsType<WebpFormat>(info.Metadata.DecodedImageFormat);
        }
    }

    public static TheoryData<string, byte[]> OtherFormats => new()
    {
        { "tiff", Encode(new TiffEncoder()) },
        { "jpeg", Encode(new JpegEncoder()) },
        { "png", Encode(new PngEncoder()) },
        { "gif", Encode(new GifEncoder()) },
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
        var bytes = Encode(new WebpEncoder())[..20].Concat(Encode(new TiffEncoder())).ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);

        Assert.False((await _service.UploadPhotoAsync(Upload(bytes), "user")).Success);
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task RejectsOtherContentType() =>
        Assert.NotNull(await _service.ValidatePhotoAsync(Upload(Encode(new WebpEncoder()), "image/jpeg")));

    [Theory]
    [InlineData(256, 256, true)]
    [InlineData(2048, 2048, true)]
    [InlineData(255, 400, false)]
    [InlineData(400, 255, false)]
    [InlineData(2049, 400, false)]
    [InlineData(400, 2049, false)]
    public async Task LimitsDimensions(int width, int height, bool accepted) =>
        Assert.Equal(accepted, await _service.ValidatePhotoAsync(Upload(Encode(new WebpEncoder(), width, height))) == null);

    [Fact]
    public async Task RejectsLargeFile() =>
        Assert.Contains("1 MB", await _service.ValidatePhotoAsync(Upload(new byte[ProfilePhotoService.MaxFileSize + 1])));

    [Fact]
    public async Task RejectsAnimation() =>
        Assert.NotNull(await _service.ValidatePhotoAsync(Upload(Encode(new WebpEncoder(), frames: 3))));

    [Fact]
    public async Task RejectsExtraBytes() =>
        Assert.NotNull(await _service.ValidatePhotoAsync(Upload([.. Encode(new WebpEncoder()), 1, 2])));

    [Theory]
    [InlineData("ICCP", 0x20)]
    [InlineData("EXIF", 0x08)]
    [InlineData("XMP ", 0x04)]
    public async Task IgnoresMetadataAndDoesNotStoreIt(string chunk, byte flag)
    {
        var marker = System.Text.Encoding.ASCII.GetBytes("not a real profile, must not be read or kept");
        var result = await _service.UploadPhotoAsync(Upload(WithChunk(Encode(new WebpEncoder()), chunk, flag, marker)), "user");

        Assert.True(result.Success, result.ErrorMessage);
        foreach (var name in StoredFiles())
        {
            Assert.True(File.ReadAllBytes(Path.Combine(_folder, name)).AsSpan().IndexOf("must not be"u8) < 0);
        }
    }

    [Fact]
    public async Task ReplacesOldPhotoOnlyWhenNewOneIsStored()
    {
        var first = await _service.UploadPhotoAsync(Upload(Encode(new WebpEncoder())), "user");
        var other = await _service.UploadPhotoAsync(Upload(Encode(new WebpEncoder())), "other");

        var damaged = Encode(new WebpEncoder());
        damaged.AsSpan(30).Fill(0xFF);
        await _service.UploadPhotoAsync(Upload(Encode(new PngEncoder())), "user");
        await _service.UploadPhotoAsync(Upload(damaged[..^10]), "user");
        Assert.Contains(first.FileName, StoredFiles());
        Assert.Equal(8, StoredFiles().Length);

        var second = await _service.UploadPhotoAsync(Upload(Encode(new WebpEncoder())), "user");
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
        var sources = new[] { Encode(new WebpEncoder { FileFormat = WebpFileFormatType.Lossy }), Encode(new WebpEncoder { FileFormat = WebpFileFormatType.Lossless }) };
        for (var i = 0; i < 200; i++)
        {
            var bytes = (byte[])sources[i % 2].Clone();
            for (var change = 0; change < 5; change++) bytes[random.Next(20, bytes.Length)] = (byte)random.Next(256);
            var result = await _service.UploadPhotoAsync(Upload(bytes), $"u{i}");
            Assert.Equal(result.Success ? 4 : 0, Directory.GetFiles(_folder, $"u{i}_*").Length);
        }
    }
}
