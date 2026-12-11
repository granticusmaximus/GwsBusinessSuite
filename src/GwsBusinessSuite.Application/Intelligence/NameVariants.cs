using System.Globalization;
using System.Text;

namespace GwsBusinessSuite.Application.Intelligence;

// Name variants (11-12-26, people search unit 2). People are written down in many ways: a
// nickname (Bill for William), a spelling (Mohammed, Muhammad), another script (Владимир, Βασίλης,
// 김정은, محمد), or family name first. NameMatcher counts these as the same name with a reason, and
// People search can search a person under up to MaxExtraVariants other forms at once, chosen from
// Variants().
public static class NameVariants
{
    public const int MaxExtraVariants = 3;

    // Given-name groups: each name in a group is a common form of the others. Spelling variants of
    // the same name (Mohammed, Muhammad) are groups too.
    private static readonly string[][] Groups =
    [
        ["william", "bill", "billy", "will", "willy", "liam", "wilhelm", "guillaume", "guillermo"],
        ["robert", "bob", "bobby", "rob", "robbie", "bert", "roberto"],
        ["richard", "dick", "rick", "ricky", "rich", "ricardo"],
        ["james", "jim", "jimmy", "jamie", "diego", "jaime", "seamus"],
        ["john", "jack", "johnny", "juan", "johann", "johannes", "jean", "giovanni", "ivan", "sean", "ian", "evan", "jan"],
        ["joseph", "joe", "joey", "jose", "giuseppe", "josef", "yosef", "yusuf", "yousef", "youssef"],
        ["michael", "mike", "mick", "mickey", "miguel", "michel", "mikhail", "michele"],
        ["thomas", "tom", "tommy", "tomas", "tomasz"],
        ["charles", "charlie", "chuck", "carlos", "carl", "karl", "carlo"],
        ["edward", "ed", "eddie", "ted", "ned", "eduardo", "edouard"],
        ["henry", "harry", "hank", "enrique", "henri", "heinrich"],
        ["anthony", "tony", "antonio", "anton", "antoine"],
        ["alexander", "alex", "sasha", "alejandro", "alessandro", "aleksandr", "alexandre", "sandy"],
        ["alexandra", "alex", "sasha", "alejandra", "alessandra", "aleksandra", "sandra"],
        ["andrew", "andy", "drew", "andres", "andrea", "andreas", "andrei", "andrey"],
        ["daniel", "dan", "danny"],
        ["david", "dave", "davey"],
        ["peter", "pete", "pedro", "pierre", "pietro", "pyotr", "piotr"],
        ["paul", "pablo", "paolo", "pavel"],
        ["stephen", "steven", "steve", "stefan", "esteban", "stepan", "etienne"],
        ["nicholas", "nick", "nicky", "nicolas", "nikolai", "nikolay", "niklas", "klaus"],
        ["christopher", "chris", "kit", "cristobal", "christoph"],
        ["matthew", "matt", "mateo", "matteo", "matthias", "matvei"],
        ["benjamin", "ben", "benny", "benji"],
        ["samuel", "sam", "sammy"],
        ["jonathan", "jon", "jonny"],
        ["timothy", "tim", "timmy"],
        ["gregory", "greg", "grigory", "gregorio"],
        ["lawrence", "larry", "laurence", "lorenzo", "laurent"],
        ["donald", "don", "donnie"],
        ["ronald", "ron", "ronnie"],
        ["kenneth", "ken", "kenny"],
        ["frederick", "fred", "freddie", "fritz", "federico"],
        ["francis", "frank", "frankie", "francisco", "francesco", "franz", "francois", "paco"],
        ["patrick", "pat", "paddy", "patricio"],
        ["raymond", "ray", "ramon"],
        ["gerald", "gerry", "jerry"],
        ["jeffrey", "jeff", "geoffrey", "geoff"],
        ["elizabeth", "liz", "lizzie", "beth", "betty", "eliza", "elisabeth", "isabel", "isabella", "elsa", "bess"],
        ["margaret", "maggie", "meg", "peggy", "marge", "margarita", "greta", "rita"],
        ["catherine", "katherine", "kathryn", "kate", "katie", "kathy", "cathy", "catalina", "katarina", "ekaterina", "katya"],
        ["jennifer", "jen", "jenny"],
        ["susan", "sue", "susie", "suzanne", "susanna"],
        ["deborah", "debbie", "deb", "debra"],
        ["rebecca", "becky", "becca"],
        ["patricia", "pat", "patty", "trish", "tricia"],
        ["victoria", "vicky", "tori"],
        ["christine", "chris", "christina", "kristina", "tina", "kristin"],
        ["barbara", "barb", "babs"],
        ["dorothy", "dot", "dottie", "dora"],
        ["mary", "maria", "marie", "molly", "polly", "mariya", "miriam", "maryam"],
        ["anne", "ann", "anna", "annie", "hannah", "ana", "anya"],
        ["helen", "helena", "elena", "ellen", "lena", "elaine"],
        ["eugene", "gene", "evgeny", "yevgeny", "eugenio"],
        ["vladimir", "vova", "volodymyr"],
        ["dmitry", "dmitri", "dmitriy", "dima"],
        ["sergey", "sergei", "serge", "sergio"],
        ["muhammad", "mohammed", "mohamed", "mohammad", "muhammed", "mohamad", "mehmet"],
        ["ahmed", "ahmad", "ahmet"],
        ["hussein", "husain", "hussain", "husayn", "hosein", "hossein"],
        ["hassan", "hasan"],
        ["abdullah", "abdallah", "abdulla"],
        ["ibrahim", "ebrahim", "abraham", "avraham"],
        ["mustafa", "mostafa", "moustafa"],
        ["mahmoud", "mahmud", "mahmood"],
        ["omar", "umar", "omer"],
        ["khalid", "khaled"],
        ["ali", "aly"],
        ["fatima", "fatma", "fatemeh"],
        ["aisha", "ayesha", "aishah"],
        ["ismail", "ismael", "ishmael"],
        ["suleiman", "sulaiman", "suleyman", "solomon", "shlomo"],
        ["moses", "musa", "moshe", "moises"],
        ["jacob", "jake", "yaakov", "yakov", "jakob", "yakub", "iago", "santiago"],
        ["isaac", "ike", "yitzhak", "ishaq"],
        ["zhang", "chang", "cheung"],
        ["wang", "wong"],
        ["chen", "chan"],
        ["zhou", "chou", "chow"],
        ["li", "lee"],
        ["kim", "gim"],
        ["park", "bak", "pak"],
        ["choi", "choe"],
        ["jung", "jeong", "chung"],
    ];

    private static readonly Dictionary<string, int[]> GroupOf = BuildIndex();

    private static Dictionary<string, int[]> BuildIndex()
    {
        var index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < Groups.Length; i++)
            foreach (var name in Groups[i])
            {
                if (!index.TryGetValue(name, out var list)) index[name] = list = [];
                list.Add(i);
            }
        return index.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
    }

    // Whether two (normalised) words are forms of the same given name, or spellings of it.
    public static bool SameName(string a, string b) =>
        a != b && GroupOf.TryGetValue(a, out var ga) && GroupOf.TryGetValue(b, out var gb) && ga.Intersect(gb).Any();

    // The other forms of a word, in the dictionary's order.
    public static IReadOnlyList<string> FormsOf(string word) =>
        GroupOf.TryGetValue(word, out var groups)
            ? groups.SelectMany(g => Groups[g]).Where(n => n != word).Distinct(StringComparer.Ordinal).ToList()
            : [];

    // Forms worth searching as well as the name typed: the name in Latin letters when it was typed
    // in another script, and the common forms of the first name. Word order isn't offered: matching
    // already ignores it.
    public static IReadOnlyList<NameVariant> Variants(string? name)
    {
        var typed = (name ?? string.Empty).Trim();
        var normal = NameMatcher.Normalize(typed);
        var words = normal.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = new List<NameVariant>();
        void Add(string text, string why)
        {
            if (text.Length < 3) return;
            var key = PeopleSafeguards.SubjectKey(text);
            if (key == PeopleSafeguards.SubjectKey(typed) && !(why == LatinWhy && text != typed)) return;
            if (found.Any(f => f.Text == text)) return;
            found.Add(new NameVariant(text, why));
        }
        if (words.Length == 0) return found;
        var latin = Title(string.Join(' ', words));
        if (!IsLatin(typed)) Add(latin, LatinWhy);
        foreach (var form in FormsOf(words[0]).Take(6))
            Add(Title(string.Join(' ', new[] { form }.Concat(words.Skip(1)))), $"{Title(form)} is a form of {Title(words[0])}");
        return found.Take(10).ToList();
    }

    private const string LatinWhy = "In Latin letters";

    // The ISO 639-1 language whose search finds a name written in this script, or null for Latin.
    public static string? ScriptLanguage(string? name)
    {
        foreach (var c in name ?? string.Empty)
        {
            if (c is >= 'Ѐ' and <= 'ӿ') return "ru";
            if (c is >= 'Ͱ' and <= 'Ͽ') return "el";
            if (c is >= '؀' and <= 'ۿ') return "ar";
            if (c is >= '֐' and <= '׿') return "he";
            if (c is >= '가' and <= '힣') return "ko";
            if (c is >= '぀' and <= 'ヿ') return "ja";
            if (c is >= '一' and <= '鿿') return "zh";
        }
        return null;
    }

    private static bool IsLatin(string text) => ScriptLanguage(text) is null;

    private static string Title(string text) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text);

    // ---- Transliteration, used by NameMatcher.Normalize ----

    private static readonly Dictionary<char, string> Greek = new()
    {
        ['α'] = "a", ['β'] = "v", ['γ'] = "g", ['δ'] = "d", ['ε'] = "e", ['ζ'] = "z", ['η'] = "i", ['θ'] = "th", ['ι'] = "i",
        ['κ'] = "k", ['λ'] = "l", ['μ'] = "m", ['ν'] = "n", ['ξ'] = "x", ['ο'] = "o", ['π'] = "p", ['ρ'] = "r", ['σ'] = "s",
        ['ς'] = "s", ['τ'] = "t", ['υ'] = "y", ['φ'] = "f", ['χ'] = "ch", ['ψ'] = "ps", ['ω'] = "o"
    };

    private static readonly Dictionary<char, string> Arabic = new()
    {
        ['ا'] = "a", ['أ'] = "a", ['إ'] = "i", ['آ'] = "a", ['ب'] = "b", ['ت'] = "t", ['ث'] = "th", ['ج'] = "j", ['ح'] = "h",
        ['خ'] = "kh", ['د'] = "d", ['ذ'] = "dh", ['ر'] = "r", ['ز'] = "z", ['س'] = "s", ['ش'] = "sh", ['ص'] = "s", ['ض'] = "d",
        ['ط'] = "t", ['ظ'] = "z", ['ع'] = "", ['غ'] = "gh", ['ف'] = "f", ['ق'] = "q", ['ك'] = "k", ['ل'] = "l", ['م'] = "m",
        ['ن'] = "n", ['ه'] = "h", ['ة'] = "a", ['و'] = "w", ['ي'] = "y", ['ى'] = "a", ['ء'] = "", ['ؤ'] = "", ['ئ'] = "",
        ['پ'] = "p", ['چ'] = "ch", ['ژ'] = "zh", ['گ'] = "g", ['ک'] = "k", ['ی'] = "y"
    };

    // Common Arabic names written as they usually appear in Latin letters: Arabic script leaves
    // out most vowels, so letter-by-letter gives "mhmd" for Muhammad.
    private static readonly Dictionary<string, string> ArabicNames = new(StringComparer.Ordinal)
    {
        ["محمد"] = "muhammad", ["أحمد"] = "ahmed", ["احمد"] = "ahmed", ["علي"] = "ali", ["حسن"] = "hassan", ["حسين"] = "hussein",
        ["عبدالله"] = "abdullah", ["عبد"] = "abd", ["الله"] = "allah", ["خالد"] = "khalid", ["عمر"] = "omar", ["يوسف"] = "yusuf",
        ["إبراهيم"] = "ibrahim", ["ابراهيم"] = "ibrahim", ["مصطفى"] = "mustafa", ["محمود"] = "mahmoud", ["سعيد"] = "said",
        ["فاطمة"] = "fatima", ["عائشة"] = "aisha", ["مريم"] = "maryam", ["بن"] = "bin", ["سليمان"] = "suleiman", ["إسماعيل"] = "ismail",
        ["اسماعيل"] = "ismail", ["موسى"] = "musa", ["عيسى"] = "isa", ["صالح"] = "salih", ["جمال"] = "jamal", ["كريم"] = "karim",
        ["ناصر"] = "nasser", ["طارق"] = "tariq", ["زيد"] = "zaid", ["بشار"] = "bashar", ["الأسد"] = "al assad", ["الاسد"] = "al assad",
        ["أسامة"] = "osama", ["اسامة"] = "osama", ["حمد"] = "hamad", ["سلمان"] = "salman", ["فيصل"] = "faisal", ["عثمان"] = "osman", ["صلاح"] = "salah"
    };

    private static readonly Dictionary<char, string> Hebrew = new()
    {
        ['א'] = "a", ['ב'] = "b", ['ג'] = "g", ['ד'] = "d", ['ה'] = "h", ['ו'] = "v", ['ז'] = "z", ['ח'] = "ch", ['ט'] = "t",
        ['י'] = "y", ['כ'] = "k", ['ך'] = "k", ['ל'] = "l", ['מ'] = "m", ['ם'] = "m", ['נ'] = "n", ['ן'] = "n", ['ס'] = "s",
        ['ע'] = "", ['פ'] = "p", ['ף'] = "f", ['צ'] = "ts", ['ץ'] = "ts", ['ק'] = "k", ['ר'] = "r", ['ש'] = "sh", ['ת'] = "t"
    };

    private static readonly string[] HangulInitial = ["g", "kk", "n", "d", "tt", "r", "m", "b", "pp", "s", "ss", "", "j", "jj", "ch", "k", "t", "p", "h"];
    private static readonly string[] HangulMedial = ["a", "ae", "ya", "yae", "eo", "e", "yeo", "ye", "o", "wa", "wae", "oe", "yo", "u", "wo", "we", "wi", "yu", "eu", "ui", "i"];
    private static readonly string[] HangulFinal = ["", "k", "k", "k", "n", "n", "n", "t", "l", "k", "m", "l", "l", "l", "p", "l", "m", "p", "p", "t", "t", "ng", "t", "t", "k", "t", "p", "t"];

    // Korean family names as they're usually written (Kim, Lee, Park), not as Revised Romanization
    // spells them (Gim, I, Bak).
    private static readonly Dictionary<char, string> KoreanSurnames = new()
    {
        ['김'] = "kim", ['이'] = "lee", ['박'] = "park", ['최'] = "choi", ['정'] = "jung", ['강'] = "kang", ['조'] = "cho",
        ['윤'] = "yoon", ['장'] = "jang", ['임'] = "lim", ['한'] = "han", ['오'] = "oh", ['서'] = "seo", ['신'] = "shin",
        ['권'] = "kwon", ['황'] = "hwang", ['안'] = "ahn", ['송'] = "song", ['류'] = "ryu", ['홍'] = "hong", ['문'] = "moon",
        ['양'] = "yang", ['손'] = "son", ['배'] = "bae", ['백'] = "baek", ['허'] = "heo", ['노'] = "roh", ['남'] = "nam"
    };

    private static readonly Dictionary<char, string> Kana = BuildKana();

    private static Dictionary<char, string> BuildKana()
    {
        // Hiragana in gojūon order with Hepburn readings; katakana is the same table 0x60 higher.
        var readings = new (char Kana, string Latin)[]
        {
            ('あ', "a"), ('い', "i"), ('う', "u"), ('え', "e"), ('お', "o"), ('か', "ka"), ('き', "ki"), ('く', "ku"), ('け', "ke"), ('こ', "ko"),
            ('が', "ga"), ('ぎ', "gi"), ('ぐ', "gu"), ('げ', "ge"), ('ご', "go"), ('さ', "sa"), ('し', "shi"), ('す', "su"), ('せ', "se"), ('そ', "so"),
            ('ざ', "za"), ('じ', "ji"), ('ず', "zu"), ('ぜ', "ze"), ('ぞ', "zo"), ('た', "ta"), ('ち', "chi"), ('つ', "tsu"), ('て', "te"), ('と', "to"),
            ('だ', "da"), ('ぢ', "ji"), ('づ', "zu"), ('で', "de"), ('ど', "do"), ('な', "na"), ('に', "ni"), ('ぬ', "nu"), ('ね', "ne"), ('の', "no"),
            ('は', "ha"), ('ひ', "hi"), ('ふ', "fu"), ('へ', "he"), ('ほ', "ho"), ('ば', "ba"), ('び', "bi"), ('ぶ', "bu"), ('べ', "be"), ('ぼ', "bo"),
            ('ぱ', "pa"), ('ぴ', "pi"), ('ぷ', "pu"), ('ぺ', "pe"), ('ぽ', "po"), ('ま', "ma"), ('み', "mi"), ('む', "mu"), ('め', "me"), ('も', "mo"),
            ('や', "ya"), ('ゆ', "yu"), ('よ', "yo"), ('ら', "ra"), ('り', "ri"), ('る', "ru"), ('れ', "re"), ('ろ', "ro"), ('わ', "wa"), ('を', "o"),
            ('ん', "n"), ('ゃ', "ya"), ('ゅ', "yu"), ('ょ', "yo"), ('っ', ""), ('ー', "")
        };
        var map = new Dictionary<char, string>();
        foreach (var (kana, latin) in readings)
        {
            map[kana] = latin;
            if (kana is >= 'ぁ' and <= 'ゖ') map[(char)(kana + 0x60)] = latin;
        }
        return map;
    }

    // Plain Latin letters for one word written in Greek, Arabic, Hebrew, Hangul or kana; the word
    // unchanged when it's in none of them. Cyrillic is handled by NameMatcher itself.
    public static string Transliterate(string word)
    {
        if (ArabicNames.TryGetValue(word, out var known)) return known;
        if (word.Length > 2 && word.StartsWith("ال", StringComparison.Ordinal) && ArabicNames.TryGetValue(word[2..], out var withAl)) return "al " + withAl;
        var builder = new StringBuilder(word.Length * 2);
        for (var i = 0; i < word.Length; i++)
        {
            var c = word[i];
            if (c is >= '\u0370' and <= '\u03FF' && !Greek.ContainsKey(c) && c.ToString().Normalize(NormalizationForm.FormD) is { Length: > 0 } plain)
                c = plain[0];
            // Greek ου is one sound, "ou" (Papadopoulos).
            if (c == 'ο' && i + 1 < word.Length && word[i + 1] is 'υ' or 'ύ')
            {
                builder.Append("ou");
                i++;
                continue;
            }
            if (Greek.TryGetValue(c, out var g)) builder.Append(g);
            else if (Arabic.TryGetValue(c, out var a)) builder.Append(a);
            else if (Hebrew.TryGetValue(c, out var h)) builder.Append(h);
            else if (Kana.TryGetValue(c, out var k))
            {
                // Small ya/yu/yo after an -i syllable: kya, sha, cho.
                if (c is 'ゃ' or 'ゅ' or 'ょ' or 'ャ' or 'ュ' or 'ョ' && builder.Length > 0 && builder[^1] == 'i')
                {
                    builder.Length--;
                    if (builder.Length > 1 && builder[^1] == 'h' && (builder[^2] is 's' or 'c')) builder.Append(k[1..]);
                    else if (builder.Length > 0 && builder[^1] == 'j') builder.Append(k[1..]);
                    else builder.Append(k);
                }
                else builder.Append(k);
            }
            else if (c is >= '가' and <= '힣')
            {
                if (i == 0 && word.Length is >= 2 and <= 4 && KoreanSurnames.TryGetValue(c, out var surname))
                {
                    builder.Append(surname).Append(' ');
                    continue;
                }
                var index = c - 0xAC00;
                builder.Append(HangulInitial[index / (21 * 28)]).Append(HangulMedial[index % (21 * 28) / 28]).Append(HangulFinal[index % 28]);
            }
            else builder.Append(c);
        }
        return builder.ToString();
    }

    public static bool NeedsTransliteration(char c) =>
        c is >= '\u0370' and <= '\u03FF' || Arabic.ContainsKey(c) || Hebrew.ContainsKey(c) || Kana.ContainsKey(c) || c is >= '가' and <= '힣';
}

public sealed record NameVariant(string Text, string Why);
