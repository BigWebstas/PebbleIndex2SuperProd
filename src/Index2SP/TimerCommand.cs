using System.Globalization;
using System.Text.RegularExpressions;

namespace Index2SP;

public enum TimerAction { Set, Stop, Pause, Resume, Query }

/// <summary>
/// A spoken timer request. <paramref name="Name"/> is what the timer was called ("pasta", or
/// "10 minute" when referred to by its length), blank when none was given.
/// <paramref name="Certain"/> is false when the words only make sense as a timer request if a timer
/// of that name exists ("how much time is left on the pasta").
/// </summary>
public sealed record TimerCommand(TimerAction Action, string Name = "", TimeSpan? Duration = null, bool All = false, bool Certain = true)
{
    private const int MaxNameWords = 6;

    private static readonly HashSet<string> Politeness = new() { "please", "hey", "ok", "okay", "can", "could", "you", "jarvis" };
    private static readonly HashSet<string> SetVerbs = new() { "set", "start", "create", "make", "begin", "new" };
    private static readonly HashSet<string> Filler = new() { "a", "an", "the", "my", "for", "on", "to", "of", "called", "named", "new", "up", "please" };
    private static readonly HashSet<string> QueryFiller = new()
    {
        "how", "much", "many", "long", "longer", "time", "is", "are", "there", "left", "remaining", "what", "whats", "status",
        "running", "check", "do", "i", "have", "does", "it", "in", "until", "till", "done", "active", "which",
    };

    private static readonly Dictionary<string, TimerAction> Controls = new()
    {
        ["stop"] = TimerAction.Stop, ["cancel"] = TimerAction.Stop, ["end"] = TimerAction.Stop,
        ["delete"] = TimerAction.Stop, ["clear"] = TimerAction.Stop,
        ["pause"] = TimerAction.Pause,
        ["resume"] = TimerAction.Resume, ["unpause"] = TimerAction.Resume, ["continue"] = TimerAction.Resume,
    };

    private static readonly Dictionary<string, int> Units = new()
    {
        ["second"] = 1, ["seconds"] = 1, ["sec"] = 1, ["secs"] = 1, ["s"] = 1,
        ["minute"] = 60, ["minutes"] = 60, ["min"] = 60, ["mins"] = 60, ["m"] = 60,
        ["hour"] = 3600, ["hours"] = 3600, ["hr"] = 3600, ["hrs"] = 3600, ["h"] = 3600,
    };

    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];
    private static readonly string[] Tens = ["twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    /// <summary>The timer request in <paramref name="text"/>, or null when it isn't one.</summary>
    public static TimerCommand? Parse(string? text)
    {
        var words = Tokenize(text).SkipWhile(Politeness.Contains).ToList();
        if (words.Count == 0) return null;

        var first = words[0];
        var timerAt = words.FindIndex(w => w is "timer" or "timers");

        if (timerAt >= 0 && Controls.TryGetValue(first, out var control))
        {
            var rest = words.Skip(1).ToList();
            var all = rest.Remove("all") || (rest.Contains("timers") && NameFrom(rest).Length == 0);
            var name = NameFrom(rest);
            return WordCount(name) > MaxNameWords ? null : new(control, name, All: all);
        }

        if (IsQuery(words, timerAt >= 0))
        {
            var rest = words.Where(w => !QueryFiller.Contains(w)).ToList();
            rest.Remove("all");
            var name = NameFrom(rest);
            return WordCount(name) > MaxNameWords
                ? null
                : new(TimerAction.Query, name, Certain: name.Length == 0 || (timerAt >= 0 && first != "check"));
        }

        if (timerAt < 0) return null;

        var (duration, start, end) = FindDuration(words);
        var leadIn = words.TakeWhile(w => w is "a" or "an" or "the").Count();
        if (!SetVerbs.Contains(first) && timerAt != leadIn && !(duration is not null && start <= leadIn)) return null;

        var remaining = words.ToList();
        if (duration is not null) remaining.RemoveRange(start, end - start);
        if (SetVerbs.Contains(first)) remaining.RemoveAt(0);
        var label = NameFrom(remaining);

        // "set a timer" is clearly a timer with the length missing; "set up the sprinkler timer" isn't.
        if (duration is null && (label.Length > 0 || !SetVerbs.Contains(first))) return null;
        return WordCount(label) > MaxNameWords ? null : new(TimerAction.Set, label, duration);
    }

    private static bool IsQuery(List<string> words, bool hasTimer)
    {
        var asks = words.Any(w => w is "left" or "remaining" or "longer");
        return words[0] switch
        {
            "how" => words.Count > 1 && words[1] is "much" or "long" or "many" && (asks || hasTimer),
            "time" => asks,
            "what" or "whats" or "which" => hasTimer || (asks && words.Contains("time")),
            "timer" or "timers" => asks || words.Contains("status"),
            "check" => hasTimer,
            _ => false,
        };
    }

    /// <summary>What's left once filler is trimmed from both ends and "timer" removed. A length
    /// ("ten minutes") is rewritten the way unnamed timers are labelled ("10 minute").</summary>
    private static string NameFrom(List<string> words)
    {
        var name = words.Where(w => w is not ("timer" or "timers")).ToList();
        var (duration, start, end) = FindDuration(name);
        if (duration is { } d)
        {
            name.RemoveRange(start, end - start);
            name.Insert(start, LengthLabel(d));
        }
        while (name.Count > 0 && Filler.Contains(name[0])) name.RemoveAt(0);
        while (name.Count > 0 && Filler.Contains(name[^1])) name.RemoveAt(name.Count - 1);
        return string.Join(' ', name);
    }

    /// <summary>A typed timer name in the form spoken ones have, so it can be referred to by voice.</summary>
    internal static string CleanName(string? typed) =>
        string.Join(' ', NameFrom(Tokenize(typed)).Split(' ').Take(MaxNameWords));

    private static int WordCount(string s) => s.Length == 0 ? 0 : s.Split(' ').Length;

    private static List<string> Tokenize(string? text) =>
        Regex.Matches((text ?? "").ToLowerInvariant().Replace("'", "").Replace("’", ""), @"\d+(?:\.\d+)?|\p{L}+")
            .Select(m => m.Value).ToList();

    // ---- durations ---------------------------------------------------

    private static (TimeSpan? Duration, int Start, int End) FindDuration(List<string> words)
    {
        for (var i = 0; i < words.Count; i++)
        {
            var at = i;
            double total = 0;
            while (true)
            {
                var next = at > i && at < words.Count && words[at] == "and" ? at + 1 : at;
                if (!TryReadPart(words, ref next, out var seconds)) break;
                total += seconds;
                at = next;
            }
            if (at > i) return (TimeSpan.FromSeconds(Math.Min(Math.Round(total), int.MaxValue)), i, at);
        }
        return (null, 0, 0);
    }

    /// <summary>One number + unit: "10 minutes", "an hour and a half", "two and a half hours", "half an hour".</summary>
    private static bool TryReadPart(List<string> words, ref int at, out double seconds)
    {
        seconds = 0;
        var i = at;
        string Word(int n) => n < words.Count ? words[n] : "";
        bool AndAHalf(int n) => Word(n) == "and" && Word(n + 1) == "a" && Word(n + 2) == "half";

        double number;
        var fraction = Word(i) == "a" && Word(i + 1) is "half" or "quarter" ? i + 1 : i;
        if (Word(fraction) is "half" or "quarter")
        {
            number = Word(fraction) == "half" ? 0.5 : 0.25;
            i = fraction + 1;
            if (Word(i) == "of") i++;
            if (Word(i) is "a" or "an") i++;
        }
        else if (Word(i) is "a" or "an")
        {
            number = 1;
            i++;
        }
        else if (!TryReadNumber(words, ref i, out number)) return false;

        if (AndAHalf(i)) { number += 0.5; i += 3; }
        if (!Units.TryGetValue(Word(i), out var unit)) return false;
        i++;
        if (AndAHalf(i) && !Units.ContainsKey(Word(i + 3))) { number += 0.5; i += 3; }

        seconds = number * unit;
        at = i;
        return true;
    }

    private static bool TryReadNumber(List<string> words, ref int at, out double number)
    {
        number = 0;
        if (at >= words.Count) return false;
        if (double.TryParse(words[at], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number))
        {
            at++;
            return true;
        }

        var i = at;
        if (i + 1 < words.Count && words[i + 1] == "hundred" && Array.IndexOf(Ones, words[i]) is > 0 and < 10 and var hundreds)
        {
            number = hundreds * 100;
            i += 2;
            if (i < words.Count && words[i] == "and") i++;
        }
        if (i < words.Count && Array.IndexOf(Tens, words[i]) is >= 0 and var tens)
        {
            number += (tens + 2) * 10;
            i++;
            if (i < words.Count && Array.IndexOf(Ones, words[i]) is > 0 and < 10 and var ones) { number += ones; i++; }
        }
        else if (i < words.Count && Array.IndexOf(Ones, words[i]) is >= 0 and var small)
        {
            number += small;
            i++;
        }
        if (i == at) return false;
        at = i;
        return true;
    }

    /// <summary>How an unnamed timer is referred to: "10 minute", "1 hour 30 minute".</summary>
    internal static string LengthLabel(TimeSpan d) => Join(d, plural: false);

    /// <summary>"1 hour 5 minutes", "45 seconds". Rounded up to a whole second.</summary>
    internal static string Describe(TimeSpan d) => Join(TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling(d.TotalSeconds))), plural: true);

    private static string Join(TimeSpan d, bool plural)
    {
        var parts = new List<string>();
        void Add(int n, string unit) { if (n > 0) parts.Add($"{n} {unit}{(plural && n != 1 ? "s" : "")}"); }
        Add((int)d.TotalHours, "hour");
        Add(d.Minutes, "minute");
        Add(d.Seconds, "second");
        return parts.Count == 0 ? (plural ? "0 seconds" : "0 second") : string.Join(' ', parts);
    }
}
