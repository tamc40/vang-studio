using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;

namespace GPUVoiceWpf;

public static class ScriptParser
{
    public const int MaxSegmentCharacters = 360;
    private static readonly Regex TagPattern = new(
        @"\[(?<tag>[^\]\r\n]{1,48})\]|<(?<angle>cười|cuoi|thở[ _-]?dài|tho[ _-]?dai|laughter|sigh)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex LetterTokenPattern = new(@"\p{L}+", RegexOptions.Compiled);
    private static readonly HashSet<string> PreservedAcronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        "AI", "API", "CPU", "FPT", "GPU", "HTTP", "HTTPS", "MP3", "NVME", "RAM", "RX", "SRT", "SSD", "TTS", "URL", "USB", "WAV"
    };

    public static ScriptParseResult Parse(string script, bool interpretTags, string globalInstruction, double strength)
    {
        if (string.IsNullOrWhiteSpace(script))
            throw new InvalidOperationException("Không có nội dung để tạo giọng.");

        if (!interpretTags)
        {
            string clean = TagPattern.Replace(script, "").Trim();
            if (clean.Length == 0)
                throw new InvalidOperationException("Không có nội dung sau khi bỏ các tag.");
            IReadOnlyList<SpeechSegment> split = SplitForProsody(new SpeechSegment("neutral", clean, globalInstruction, 1D));
            var splitNotes = new List<string>();
            if (split.Count > 1) splitNotes.Add($"Đã chia thành {split.Count} câu/đoạn và sẽ chèn khoảng nghỉ thật theo dấu câu.");
            if (split.Any(x => NormalizeForEngine(x.Text) != x.Text))
                splitNotes.Add("Cụm chữ IN HOA được đổi về chữ thường khi gửi engine để tránh đọc sai; văn bản gốc và phụ đề vẫn được giữ nguyên.");
            return new(split, splitNotes, Array.Empty<string>());
        }

        var segments = new List<SpeechSegment>();
        var notes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknownTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        MatchCollection tags = TagPattern.Matches(script);
        int cursor = 0;
        string activeTag = "neutral";
        bool previousTokenWasTag = false;

        foreach (Match match in tags)
        {
            string before = script[cursor..match.Index].Trim();
            if (before.Length > 0)
            {
                segments.Add(BuildSegment(activeTag, before, globalInstruction, strength, notes));
                previousTokenWasTag = false;
            }

            string rawTag = match.Groups["tag"].Success ? match.Groups["tag"].Value : match.Groups["angle"].Value;
            string candidate = NormalizeTag(rawTag);
            if (!IsSupported(candidate))
            {
                unknownTags.Add(rawTag.Trim());
            }
            else
            {
                if (previousTokenWasTag)
                    notes.Add("Có các tag đứng liền nhau; tag cuối sẽ áp dụng cho đoạn kế tiếp.");
                activeTag = candidate;
                previousTokenWasTag = true;
            }
            cursor = match.Index + match.Length;
        }

        string tail = script[cursor..].Trim();
        if (tail.Length > 0)
            segments.Add(BuildSegment(activeTag, tail, globalInstruction, strength, notes));

        if (segments.Count == 0)
            throw new InvalidOperationException("Không có nội dung sau các tag biểu cảm.");

        List<SpeechSegment> bounded = segments.SelectMany(SplitForProsody).ToList();
        if (bounded.Count > segments.Count)
            notes.Add($"Đã chia thành {bounded.Count} câu/đoạn và sẽ chèn khoảng nghỉ thật theo dấu câu.");
        if (bounded.Any(x => NormalizeForEngine(x.Text) != x.Text))
            notes.Add("Cụm chữ IN HOA được đổi về chữ thường khi gửi engine để tránh đọc sai; văn bản gốc và phụ đề vẫn được giữ nguyên.");

        return new(bounded, notes.ToArray(), unknownTags.ToArray());
    }

    private static IReadOnlyList<SpeechSegment> SplitForProsody(SpeechSegment segment)
    {
        string text = Regex.Replace(segment.Text.Trim().Replace("\r\n", "\n").Replace('\r', '\n'), @"[ \t]+", " ");
        string[] sentences = Regex.Split(text, @"(?<=[.!?…])\s+|[ \t]*\n+[ \t]*")
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray();
        var pieces = new List<SpeechSegment>();
        bool firstPiece = true;
        for (int sentenceIndex = 0; sentenceIndex < sentences.Length; sentenceIndex++)
        {
            string[] hardParts = SplitHard(sentences[sentenceIndex]).ToArray();
            for (int partIndex = 0; partIndex < hardParts.Length; partIndex++)
            {
                bool finalPartOfSentence = partIndex == hardParts.Length - 1;
                int pause = finalPartOfSentence ? PauseAfter(sentences[sentenceIndex]) : 120;
                pieces.Add(segment with
                {
                    Text = hardParts[partIndex],
                    PauseAfterMs = pause,
                    NativeCue = firstPiece ? segment.NativeCue : ""
                });
                firstPiece = false;
            }
        }
        return pieces;
    }

    private static int PauseAfter(string text)
    {
        string value = text.Trim().TrimEnd('"', '\'', '”', '’', ')', ']', '}');
        if (Regex.IsMatch(value, @"(?:\.{2,}|…)$")) return 520;
        if (value.EndsWith('?')) return 420;
        if (value.EndsWith('!')) return 380;
        if (value.EndsWith('.')) return 300;
        return 220;
    }

    public static string NormalizeForEngine(string text)
    {
        CultureInfo vietnamese = CultureInfo.GetCultureInfo("vi-VN");
        return LetterTokenPattern.Replace(text, match =>
        {
            string token = match.Value;
            if (token.Length < 2 || PreservedAcronyms.Contains(token)) return token;
            bool hasLetter = token.Any(char.IsLetter);
            bool allUpper = hasLetter && token == token.ToUpper(vietnamese) && token != token.ToLower(vietnamese);
            return allUpper ? token.ToLower(vietnamese) : token;
        });
    }

    public static string BuildEngineText(SpeechSegment segment)
    {
        string spoken = NormalizeForEngine(segment.Text.Trim());
        return string.IsNullOrWhiteSpace(segment.NativeCue) ? spoken : $"{segment.NativeCue} {spoken}";
    }

    private static IEnumerable<string> SplitHard(string text)
    {
        string remaining = text.Trim();
        while (remaining.Length > MaxSegmentCharacters)
        {
            int cut = remaining.LastIndexOf(' ', MaxSegmentCharacters);
            if (cut < MaxSegmentCharacters / 2) cut = MaxSegmentCharacters;
            yield return remaining[..cut].Trim();
            remaining = remaining[cut..].TrimStart();
        }
        if (remaining.Length > 0) yield return remaining;
    }

    private static SpeechSegment BuildSegment(string tag, string text, string globalInstruction, double strength, ISet<string> notes)
    {
        string instruction = globalInstruction;
        double delta = 0;
        string nativeCue = "";

        if (In(tag, "whisper", "whispering", "thì thầm"))
            instruction = "whisper";
        else if (In(tag, "excited", "hào hứng", "phấn khích"))
        {
            instruction = strength > 1.15 ? "very high pitch" : "high pitch";
            delta = 0.10;
        }
        else if (In(tag, "happy", "playful", "vui", "tinh nghịch"))
        {
            instruction = "high pitch";
            delta = 0.055;
        }
        else if (In(tag, "giggle", "giggles", "laugh", "laughs", "laughs softly", "laughter", "cười", "cuoi"))
        {
            instruction = "high pitch";
            delta = 0.055;
            nativeCue = "[laughter]";
            notes.Add("Cue cười được gửi tới OmniVoice dưới dạng [laughter]. Đây là tính năng thử nghiệm: kết quả có thể thay đổi theo giọng và seed.");
        }
        else if (In(tag, "sigh", "thở dài", "thở_dài", "tho dai", "tho_dai"))
        {
            instruction = "low pitch";
            delta = -0.035;
            nativeCue = "[sigh]";
            notes.Add("Cue thở dài được gửi tới OmniVoice dưới dạng [sigh]. Đây là tính năng thử nghiệm: kết quả có thể thay đổi theo giọng và seed.");
        }
        else if (In(tag, "dramatic", "sad", "buồn", "kịch tính"))
        {
            instruction = strength > 1.15 ? "very low pitch" : "low pitch";
            delta = -0.09;
        }
        else if (In(tag, "confident", "sarcastic", "serious", "tự tin", "mỉa mai", "nghiêm túc"))
        {
            instruction = "low pitch";
            delta = -0.035;
            notes.Add("Tag tự tin/mỉa mai/nghiêm túc hiện là mô phỏng cao độ, chưa phải cảm xúc riêng của model.");
        }
        else if (In(tag, "angry", "giận"))
        {
            instruction = "low pitch";
            delta = 0.065;
        }
        else if (In(tag, "calm", "nhẹ nhàng", "bình tĩnh"))
        {
            instruction = "moderate pitch";
            delta = -0.07;
        }

        return new(tag, text, instruction, Math.Clamp(1D + delta * strength, 0.78, 1.22), 0, nativeCue);
    }

    private static string NormalizeTag(string value) => Regex.Replace(value.Trim().ToLowerInvariant(), @"\s+", " ");

    private static bool IsSupported(string tag) => In(tag,
        "neutral", "whisper", "whispering", "thì thầm",
        "excited", "hào hứng", "phấn khích",
        "happy", "playful", "vui", "tinh nghịch",
        "giggle", "giggles", "laugh", "laughs", "laughs softly", "laughter", "cười", "cuoi",
        "sigh", "thở dài", "thở_dài", "tho dai", "tho_dai",
        "dramatic", "sad", "buồn", "kịch tính",
        "confident", "sarcastic", "serious", "tự tin", "mỉa mai", "nghiêm túc",
        "angry", "giận", "calm", "nhẹ nhàng", "bình tĩnh");

    private static bool In(string value, params string[] candidates) => candidates.Contains(value, StringComparer.OrdinalIgnoreCase);
}

public sealed record ScriptParseResult(
    IReadOnlyList<SpeechSegment> Segments,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> UnknownTags);

public sealed record SpeechSegment(
    string Tag,
    string Text,
    string Instruction,
    double Pace,
    int PauseAfterMs = 0,
    string NativeCue = "");
