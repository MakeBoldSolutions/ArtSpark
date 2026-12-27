namespace ArtSpark.Web.Options;

public class FileUploadOptions
{
    public const string SectionName = "FileUpload";

    public string ProfilePhotoPath { get; set; } = "wwwroot/uploads/profiles";
    public string CollectionMediaPath { get; set; } = "wwwroot/uploads/collections";
    public int[] ThumbnailSizes { get; set; } = [64, 128, 256];
    public int DiskUsageThresholdMB { get; set; } = 5120; // 5GB default
}
