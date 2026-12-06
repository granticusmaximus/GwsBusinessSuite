namespace GwsBusinessSuite.Application.Abstractions;

// Machine translation into English (05-12-26): LibreTranslate on the AI droplet, for World News
// headlines, far faster on CPU than the language model. Languages it doesn't have are left out of
// the answer for the language model to do.
public interface IMachineTranslator
{
    bool IsConfigured { get; }

    // English text by the caller's id. Null when the translator can't be reached; ids missing from the
    // answer are in a language it doesn't have, or came back unchanged.
    Task<IReadOnlyDictionary<string, string>?> ToEnglishAsync(IReadOnlyList<MachineTranslationItem> items, CancellationToken cancellationToken = default);
}

// Language is an English name ("Spanish"), as World News stores it.
public sealed record MachineTranslationItem(string Id, string Language, string Text);
