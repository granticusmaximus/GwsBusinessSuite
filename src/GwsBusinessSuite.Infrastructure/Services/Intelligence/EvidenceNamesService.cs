using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Names in a case's evidence file (unit C, 11-12-26). The file is opened through the case
// service, so only the case's owner gets anything back, and only its text is read.
public sealed class EvidenceNamesService(IThreatCaseService cases) : IEvidenceNamesService
{
    public async Task<EvidenceNamesResult?> NamesAsync(string owner, Guid caseId, Guid entryId, CancellationToken cancellationToken = default)
    {
        var file = await cases.OpenEvidenceAsync(caseId, entryId, owner, cancellationToken);
        if (file is null) return null;
        await using var content = file.Content;
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > AssistantAttachments.MaxBytes)
                return new EvidenceNamesResult(file.FileName, [], $"{file.FileName} is over 5 MB, too large to read for names.");
            buffer.Write(chunk, 0, read);
        }
        var (text, problem) = AssistantAttachments.Read(file.FileName, buffer.ToArray(), EvidenceNames.MaxCharacters);
        if (text is null) return new EvidenceNamesResult(file.FileName, [], problem);
        var names = EvidenceNames.Extract(text.Text);
        return new EvidenceNamesResult(file.FileName, names, names.Count == 0 ? "No names found in this file." : null);
    }
}
