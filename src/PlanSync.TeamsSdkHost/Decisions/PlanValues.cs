using System.Globalization;
using System.Text.RegularExpressions;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// A value of a plan field, understood well enough to compare it. The plan decides the KIND of a field
/// (its current value is a date, a number or plain text); a candidate must then be of the same kind.
/// </summary>
internal abstract record PlanValue
{
    /// <summary>How the value is written in a proposal and, once approved, in the Word cell.</summary>
    public abstract string Display { get; }

    /// <summary>True when both values mean the same thing ("Nov 3" and "November 3").</summary>
    public abstract bool Matches(PlanValue other);
}

/// <summary>A date written without or with a year. We never invent a year that nobody wrote.</summary>
internal sealed record DateValue(int Month, int Day, int? Year) : PlanValue
{
    public override string Display
    {
        get
        {
            string text = $"{CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(Month)} {Day}";
            return Year is null ? text : $"{text}, {Year}";
        }
    }

    /// <summary>"November 3" and "November 3, 2025" are the same date: a missing year matches any year.</summary>
    public override bool Matches(PlanValue other)
        => other is DateValue d && d.Month == Month && d.Day == Day && (Year is null || d.Year is null || Year == d.Year);
}

internal sealed record NumberValue(int Value) : PlanValue
{
    public override string Display => Value.ToString(CultureInfo.InvariantCulture);

    public override bool Matches(PlanValue other) => other is NumberValue n && n.Value == Value;
}

internal sealed record TextValue(string Text) : PlanValue
{
    public override string Display => Text;

    public override bool Matches(PlanValue other) => other is TextValue t && string.Equals(t.Text, Text, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A value found inside a sentence, with its position so that callers can look at what surrounds it.</summary>
internal sealed record ValueMention(PlanValue Value, int Index, int Length);

internal enum ValueKind
{
    Date,
    Number,
    Text,
}

/// <summary>Finds and compares dates and numbers written in English prose ("November 10", "10 Nov", "two", "2").</summary>
internal static partial class PlanValues
{
    private const string Months = "jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?";

    private static readonly string[] MonthPrefixes = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    private static readonly string[] SmallNumbers =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens = ["twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    // "November 10", "Nov. 10th, 2025". A year is only read when it looks like one (19xx or 20xx): "Nov 10 1500 attendees" has no year.
    [GeneratedRegex($@"\b(?<month>{Months})\b\.?\s+(?<day>\d{{1,2}})(?:st|nd|rd|th)?\b(?:,?\s+(?<year>(?:19|20)\d{{2}})\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex MonthFirstDate();

    // "10 November", "10th of Nov 2025"
    [GeneratedRegex($@"\b(?<day>\d{{1,2}})(?:st|nd|rd|th)?\s+(?:of\s+)?(?<month>{Months})\b\.?(?:,?\s+(?<year>(?:19|20)\d{{2}})\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex DayFirstDate();

    // "3", "three", "twenty-one"
    [GeneratedRegex(@"\b(?:(?<tens>twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)(?:[-\s](?<units>one|two|three|four|five|six|seven|eight|nine))?|(?<small>zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen)|(?<digits>\d{1,4}))\b", RegexOptions.IgnoreCase)]
    private static partial Regex NumberToken();

    /// <summary>The kind of a field is given by its CURRENT value in the plan, never by the model.</summary>
    public static ValueKind KindOf(string currentValue)
        => TryParse(ValueKind.Date, currentValue, out _) ? ValueKind.Date
            : TryParse(ValueKind.Number, currentValue, out _) ? ValueKind.Number
            : ValueKind.Text;

    /// <summary>Parses a whole string ("Nov 10", "two", "Pilot ready") as a value of the given kind.</summary>
    public static bool TryParse(ValueKind kind, string text, out PlanValue value)
    {
        string trimmed = text.Trim().TrimEnd('.').Trim();
        value = null!;

        if (trimmed.Length == 0)
        {
            return false;
        }

        if (kind == ValueKind.Text)
        {
            value = new TextValue(Regex.Replace(trimmed, @"\s+", " "));
            return true;
        }

        IReadOnlyList<ValueMention> mentions = kind == ValueKind.Date ? Dates(trimmed) : Numbers(trimmed);
        if (mentions is [{ Index: 0 } only] && only.Length == trimmed.Length)
        {
            value = only.Value;
            return true;
        }

        return false;
    }

    /// <summary>Does <paramref name="text"/> state this value? Dates and numbers are compared by meaning, text literally (as whole words).</summary>
    public static bool Mentions(PlanValue value, string text) => value switch
    {
        DateValue => Dates(text).Any(m => m.Value.Matches(value)),
        NumberValue => Numbers(text).Any(m => m.Value.Matches(value)),
        TextValue t => ContainsWords(text, t.Text),
        _ => false,
    };

    /// <summary>Case-insensitive, but not inside a longer word: "ops" is not in "stops", "Q4" is not in "Q45".</summary>
    private static bool ContainsWords(string text, string words)
        => Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(words)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<ValueMention> Dates(string text)
    {
        List<ValueMention> found = [];
        foreach (Match match in MonthFirstDate().Matches(text).Concat(DayFirstDate().Matches(text)))
        {
            // A lowercase "may" is the verb ("we may 5 ..."), not the month.
            if (match.Groups["month"].Value == "may" || !TryBuildDate(match, out DateValue? date))
            {
                continue;
            }

            if (!found.Any(f => Overlaps(f, match.Index, match.Length)))
            {
                found.Add(new ValueMention(date!, match.Index, match.Length));
            }
        }

        return [.. found.OrderBy(f => f.Index)];
    }

    /// <summary>Numbers in digits or in words. Digits that belong to a date ("10" in "November 10") are not numbers.</summary>
    public static IReadOnlyList<ValueMention> Numbers(string text)
    {
        IReadOnlyList<ValueMention> dates = Dates(text);
        List<ValueMention> found = [];

        foreach (Match match in NumberToken().Matches(text))
        {
            if (dates.Any(d => Overlaps(d, match.Index, match.Length)) || !TryBuildNumber(match, out int number))
            {
                continue;
            }

            found.Add(new ValueMention(new NumberValue(number), match.Index, match.Length));
        }

        return found;
    }

    private static bool Overlaps(ValueMention mention, int index, int length)
        => index < mention.Index + mention.Length && mention.Index < index + length;

    private static bool TryBuildDate(Match match, out DateValue? date)
    {
        date = null;
        string monthText = match.Groups["month"].Value.ToLowerInvariant();
        int month = Array.IndexOf(MonthPrefixes, monthText[..3]) + 1;
        int day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);
        int? year = match.Groups["year"].Success ? int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture) : null;

        // Year 2000 is a leap year, so "February 29" without a year is accepted.
        if (month == 0 || day < 1 || day > DateTime.DaysInMonth(year ?? 2000, month))
        {
            return false;
        }

        date = new DateValue(month, day, year);
        return true;
    }

    private static bool TryBuildNumber(Match match, out int number)
    {
        number = 0;
        if (match.Groups["digits"].Success)
        {
            return int.TryParse(match.Groups["digits"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        if (match.Groups["small"].Success)
        {
            number = Array.IndexOf(SmallNumbers, match.Groups["small"].Value.ToLowerInvariant());
            return true;
        }

        number = (Array.IndexOf(Tens, match.Groups["tens"].Value.ToLowerInvariant()) + 2) * 10;
        if (match.Groups["units"].Success)
        {
            number += Array.IndexOf(SmallNumbers, match.Groups["units"].Value.ToLowerInvariant());
        }

        return true;
    }
}
