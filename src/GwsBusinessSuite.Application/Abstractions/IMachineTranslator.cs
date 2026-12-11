namespace GwsBusinessSuite.Application.Abstractions;

// Machine translation into English (05-12-26): LibreTranslate (beside the app since 10-12-26), for World News
// headlines, far faster on CPU than the language model. Languages it doesn't have are left out of
// the answer for the language model to do.
public interface IMachineTranslator
{
    bool IsConfigured { get; }

    // English text by the caller's id. Null when the translator can't be reached; ids missing from the
    // answer are in a language it doesn't have, or came back unchanged.
    Task<IReadOnlyDictionary<string, string>?> ToEnglishAsync(IReadOnlyList<MachineTranslationItem> items, CancellationToken cancellationToken = default);

    // The languages (English names, as World News stores them) it can translate into English; empty
    // when it can't be reached. World News asks it only for these (10-12-26: a batch of languages it
    // lacked came back empty every time, so every batch fell to the slow language model).
    Task<IReadOnlyCollection<string>> LanguagesAsync(CancellationToken cancellationToken = default);
}

// Language is an English name ("Spanish"), as World News stores it.
public sealed record MachineTranslationItem(string Id, string Language, string Text);
