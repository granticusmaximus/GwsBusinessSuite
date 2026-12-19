namespace GwsBusinessSuite.Application.CmsBuilder;

public sealed class MediaAssetSummary
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public string AltText { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Url { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string Folder { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public double FocalPointX { get; set; } = 0.5;
    public double FocalPointY { get; set; } = 0.5;
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int UsageCount { get; set; }
}

public sealed record MediaAssetUsage(
    string ContentType,
    Guid ContentId,
    string Title,
    string EditHref,
    string Location);

public sealed record MediaAiMetadataSuggestion(string AltText, string Tags, string Folder);
