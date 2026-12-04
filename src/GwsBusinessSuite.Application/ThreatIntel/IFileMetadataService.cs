namespace GwsBusinessSuite.Application.ThreatIntel;

// File metadata check for the Threat Intelligence Toolbox (04-12-26), after the photo and document
// forensics tools in the OSINT kits Grant shared: what a photo, PDF or Office file says about who made
// it, with what, when and where, plus error level analysis for JPEG photos. Read in memory; nothing kept.
public interface IFileMetadataService
{
    public const long MaxBytes = 30L * 1024 * 1024;

    FileMetadataReport Analyze(byte[] content, string fileName);
}

public sealed record FileMetadataReport(
    string FileName,
    string Kind,
    long Size,
    string Sha256,
    IReadOnlyList<MetadataField> Fields,
    double? Latitude,
    double? Longitude,
    // Error level analysis of a JPEG as a PNG, base64; null for other files.
    string? ElaPngBase64,
    IReadOnlyList<string> Notes);

public sealed record MetadataField(string Name, string Value);
