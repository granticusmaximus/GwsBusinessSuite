namespace GwsBusinessSuite.Application.ContentStudio;

// The SEO title and description AI Studio gives a new draft. A cut never lands mid-word
// (19-12-26): the post page shows the description as its lead, and a hard [..155] printed
// "clean architecture thi". A long topic drops the description's closing phrases first.
public static class ContentStudioMetadata
{
    public const int MaxTitle = 60;
    public const int MaxDescription = 155;

    public static string MetaTitle(string topic) => ClipAtWord(topic.Trim(), MaxTitle);

    public static string MetaDescription(string topic)
    {
        var clean = topic.Trim();
        string[] candidates =
        [
            $"Learn {clean} with practical C# guidance, clean architecture thinking, and real-world .NET development advice.",
            $"Learn {clean} with practical C# guidance and real-world .NET advice.",
            $"Learn {clean} with practical C# guidance."
        ];
        return candidates.FirstOrDefault(candidate => candidate.Length <= MaxDescription)
            ?? ClipAtWord($"Learn {clean}", MaxDescription);
    }

    // At most max characters, cut at a word boundary and ended with an ellipsis when shortened.
    public static string ClipAtWord(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = text[..(max - 1)];
        var lastSpace = cut.LastIndexOf(' ');
        if (lastSpace > max / 2) cut = cut[..lastSpace];
        return cut.TrimEnd(' ', ',', ';', ':', '-', '&') + "\u2026";
    }
}
