using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace GPUVoiceWpf;

public sealed record PronunciationRule(string Written, string Spoken);

public static class PronunciationNormalizer
{
    // Bump this when automatic rules change so old audio cannot be restored
    // from a cache created with a different pronunciation pipeline.
    public const string Version = "vi-read-v1";
    private static readonly Regex DatePattern = new(@"(?<!\d)(?<d>\d{1,2})/(?<m>\d{1,2})/(?<y>\d{4})(?!\d)", RegexOptions.Compiled);
    private static readonly Regex TimePattern = new(@"(?<!\d)(?<h>\d{1,2}):(?<m>\d{2})(?!\d)", RegexOptions.Compiled);
    private static readonly Regex CurrencyPattern = new(@"(?<!\d)(?<n>\d{1,3}(?:\.\d{3})+|\d+)\s*(?:VNĐ|₫|đ)(?!\p{L})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly string[] Digits = { "không", "một", "hai", "ba", "bốn", "năm", "sáu", "bảy", "tám", "chín" };
    private static readonly string[] Scale = { "", "nghìn", "triệu", "tỷ" };

    public static string Apply(string text, IReadOnlyList<PronunciationRule>? rules)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var replacements = new List<string>();
        string result = text;
        foreach (PronunciationRule rule in (rules ?? Array.Empty<PronunciationRule>())
            .Where(x => !string.IsNullOrWhiteSpace(x.Written) && !string.IsNullOrWhiteSpace(x.Spoken))
            .OrderByDescending(x => x.Written.Length))
        {
            string pattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(rule.Written.Trim())}(?![\p{{L}}\p{{N}}])";
            result = Regex.Replace(result, pattern, _ =>
            {
                int index = replacements.Count;
                replacements.Add(rule.Spoken.Trim());
                return $"VANGRULEPLACEHOLDER{index}END";
            }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        result = DatePattern.Replace(result, match =>
        {
            int day = int.Parse(match.Groups["d"].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
            int year = int.Parse(match.Groups["y"].Value, CultureInfo.InvariantCulture);
            return day is >= 1 and <= 31 && month is >= 1 and <= 12
                ? $"ngày {ReadNumber(day)} tháng {ReadNumber(month)} năm {ReadNumber(year)}"
                : match.Value;
        });
        result = TimePattern.Replace(result, match =>
        {
            int hour = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
            int minute = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
            return hour is >= 0 and <= 23 && minute is >= 0 and <= 59
                ? $"{ReadNumber(hour)} giờ{(minute == 0 ? "" : " " + ReadNumber(minute) + " phút")}" : match.Value;
        });
        result = CurrencyPattern.Replace(result, match =>
        {
            string digits = match.Groups["n"].Value.Replace(".", "");
            return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value <= 999_999_999_999
                ? ReadNumber(value) + " đồng" : match.Value;
        });
        for (int i = replacements.Count - 1; i >= 0; i--)
            result = result.Replace($"VANGRULEPLACEHOLDER{i}END", replacements[i], StringComparison.Ordinal);
        return result;
    }

    public static IReadOnlyList<PronunciationRule> ParseRules(string lines)
    {
        var rules = new List<PronunciationRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in lines.Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            int arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow <= 0 || arrow + 2 >= line.Length)
                throw new InvalidDataException($"Quy tắc phải viết 'chữ gốc => cách đọc': {line}");
            string written = line[..arrow].Trim();
            string spoken = line[(arrow + 2)..].Trim();
            if (written.Length == 0 || spoken.Length == 0 || !seen.Add(written))
                throw new InvalidDataException($"Quy tắc trống hoặc trùng: {line}");
            rules.Add(new PronunciationRule(written, spoken));
        }
        return rules;
    }

    private static string ReadNumber(long value)
    {
        if (value == 0) return Digits[0];
        var groups = new List<string>();
        int level = 0;
        while (value > 0)
        {
            int group = (int)(value % 1000);
            if (group > 0) groups.Add(ReadTriplet(group, value >= 1000 && group < 100) +
                (level == 0 ? "" : " " + Scale[level]));
            value /= 1000;
            level++;
        }
        groups.Reverse();
        return string.Join(" ", groups).Trim();
    }

    private static string ReadTriplet(int value, bool fillHundreds)
    {
        int hundreds = value / 100;
        int tens = value / 10 % 10;
        int units = value % 10;
        var words = new List<string>();
        if (hundreds > 0) { words.Add(Digits[hundreds]); words.Add("trăm"); }
        else if (fillHundreds) { words.Add("không"); words.Add("trăm"); }
        if (tens >= 2) { words.Add(Digits[tens]); words.Add("mươi"); }
        else if (tens == 1) words.Add("mười");
        else if (units > 0 && (hundreds > 0 || fillHundreds)) words.Add("lẻ");
        if (units > 0)
        {
            string unit = units == 5 && tens > 0 ? "lăm" :
                units == 1 && tens >= 2 ? "mốt" : Digits[units];
            words.Add(unit);
        }
        return string.Join(" ", words);
    }
}
