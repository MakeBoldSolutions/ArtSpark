namespace ArtSpark.Web.Services;

public interface IProfilePhotoService
{
    Task<ProfilePhotoUploadResult> UploadPhotoAsync(IFormFile file, string userId, CancellationToken cancellationToken = default);
    Task<bool> DeletePhotoAsync(string userId, CancellationToken cancellationToken = default);
    string? GetPhotoUrl(string? fileName, int? size = null);

    /// <summary>Returns why the photo is not accepted, or null if it is.</summary>
    Task<string?> ValidatePhotoAsync(IFormFile file, CancellationToken cancellationToken = default);
}

public class ProfilePhotoUploadResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string? FileName { get; set; }
    public string? Thumbnail64 { get; set; }
    public string? Thumbnail128 { get; set; }
    public string? Thumbnail256 { get; set; }
}
