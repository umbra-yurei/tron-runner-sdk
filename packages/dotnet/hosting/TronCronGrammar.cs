namespace Cruma.Tron.Runner.Hosting;

/// <summary>
/// Whether Tron accepts a cron expression, decided locally so a bad one fails host startup instead of the declaration.
/// This is a port of the grammar Tron parses with (the Rust <c>cron</c> crate, 0.15): six fields (seconds, minutes,
/// hours, day of month, month, day of week) and an optional seventh (year); <c>*</c>, numbers, <c>a-b</c> ranges,
/// <c>x/step</c> periods, comma lists, English month and weekday names, <c>?</c> in the two day fields, and the
/// <c>@yearly</c>, <c>@monthly</c>, <c>@weekly</c>, <c>@daily</c> and <c>@hourly</c> shorthands. Days of week run
/// 1 (Sunday) to 7 (Saturday). The shared conformance fixture (<c>conformance/cron/cases.json</c>) pins it to Tron's
/// parser; Tron stays authoritative for what it receives.
/// </summary>
internal static class TronCronGrammar
{
    /// <summary>True when Tron's cron parser accepts <paramref name="expression"/>.</summary>
    internal static bool IsValid(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var input = new Cursor(expression);
        return (Shorthand(input) || Longhand(input)) && input.AtEnd;
    }

    private static readonly Unit Seconds = new(0, 59, null);
    private static readonly Unit Minutes = new(0, 59, null);
    private static readonly Unit Hours = new(0, 23, null);
    private static readonly Unit DaysOfMonth = new(1, 31, null);
    private static readonly Unit Months = new(1, 12, MonthNames);
    private static readonly Unit DaysOfWeek = new(1, 7, WeekdayNames);
    private static readonly Unit Years = new(1970, 2100, null);

    private static readonly string[] Shorthands = ["@yearly", "@monthly", "@weekly", "@daily", "@hourly"];

    private static uint? MonthNames(string name) => name.ToLowerInvariant() switch
    {
        "jan" or "january" => 1,
        "feb" or "february" => 2,
        "mar" or "march" => 3,
        "apr" or "april" => 4,
        "may" => 5,
        "jun" or "june" => 6,
        "jul" or "july" => 7,
        "aug" or "august" => 8,
        "sep" or "september" => 9,
        "oct" or "october" => 10,
        "nov" or "november" => 11,
        "dec" or "december" => 12,
        _ => null,
    };

    private static uint? WeekdayNames(string name) => name.ToLowerInvariant() switch
    {
        "sun" or "sunday" => 1,
        "mon" or "monday" => 2,
        "tue" or "tues" or "tuesday" => 3,
        "wed" or "wednesday" => 4,
        "thu" or "thurs" or "thursday" => 5,
        "fri" or "friday" => 6,
        "sat" or "saturday" => 7,
        _ => null,
    };

    /// <summary>One of the shorthands, with whitespace around it.</summary>
    private static bool Shorthand(Cursor input)
    {
        var start = input.Position;
        input.SkipSpace();
        foreach (var keyword in Shorthands)
        {
            if (input.Literal(keyword))
            {
                input.SkipSpace();
                return true;
            }
        }

        input.Position = start;
        return false;
    }

    /// <summary>Six fields, an optional year field, then the end of the input.</summary>
    private static bool Longhand(Cursor input)
    {
        var start = input.Position;
        var ok = Field(input, Seconds, withAny: false)
            && Field(input, Minutes, withAny: false)
            && Field(input, Hours, withAny: false)
            && Field(input, DaysOfMonth, withAny: true)
            && Field(input, Months, withAny: false)
            && Field(input, DaysOfWeek, withAny: true);
        if (ok)
        {
            var beforeYear = input.Position;
            if (!Field(input, Years, withAny: false))
            {
                input.Position = beforeYear;
            }

            ok = input.AtEnd;
        }

        if (!ok)
        {
            input.Position = start;
        }

        return ok;
    }

    /// <summary>A comma-separated list of specifiers with whitespace around it, valid for <paramref name="unit"/>.</summary>
    private static bool Field(Cursor input, Unit unit, bool withAny)
    {
        var start = input.Position;
        input.SkipSpace();
        var specifiers = new List<Root>();
        if (!RootSpecifier(input, withAny, out var first))
        {
            input.Position = start;
            return false;
        }

        specifiers.Add(first);
        while (true)
        {
            var beforeSeparator = input.Position;
            if (!input.Literal(",") || !RootSpecifier(input, withAny, out var next))
            {
                input.Position = beforeSeparator;
                break;
            }

            specifiers.Add(next);
        }

        input.SkipSpace();
        if (specifiers.All(unit.Accepts))
        {
            return true;
        }

        input.Position = start;
        return false;
    }

    private static bool RootSpecifier(Cursor input, bool withAny, out Root root)
    {
        var start = input.Position;
        if (Specifier(input, withAny, out var periodStart) && input.Literal("/") && Ordinal(input, out var step))
        {
            root = new Root(RootKind.Period, periodStart, step, null);
            return true;
        }

        input.Position = start;
        if (Specifier(input, withAny, out var specifier))
        {
            root = new Root(RootKind.Plain, specifier, 0, null);
            return true;
        }

        input.Position = start;
        if (Name(input, out var name))
        {
            root = new Root(RootKind.NamedPoint, default, 0, name);
            return true;
        }

        input.Position = start;
        root = default;
        return false;
    }

    /// <summary><c>?</c> (where allowed), <c>*</c>, a range, a number or a named range, tried in that order.</summary>
    private static bool Specifier(Cursor input, bool withAny, out Spec specifier)
    {
        var start = input.Position;
        if ((withAny && input.Literal("?")) || input.Literal("*"))
        {
            specifier = new Spec(SpecifierKind.All, 0, 0, null, null);
            return true;
        }

        if (Ordinal(input, out var from) && input.Literal("-") && Ordinal(input, out var to))
        {
            specifier = new Spec(SpecifierKind.Range, from, to, null, null);
            return true;
        }

        input.Position = start;
        if (Ordinal(input, out var point))
        {
            specifier = new Spec(SpecifierKind.Point, point, 0, null, null);
            return true;
        }

        input.Position = start;
        if (Name(input, out var fromName) && input.Literal("-") && Name(input, out var toName))
        {
            specifier = new Spec(SpecifierKind.NamedRange, 0, 0, fromName, toName);
            return true;
        }

        input.Position = start;
        specifier = default;
        return false;
    }

    /// <summary>Decimal digits that fit an unsigned 32-bit number, with whitespace around them.</summary>
    private static bool Ordinal(Cursor input, out uint value)
    {
        var start = input.Position;
        input.SkipSpace();
        var digits = input.Take(char.IsAsciiDigit);
        if (digits.Length > 0 && uint.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            input.SkipSpace();
            return true;
        }

        input.Position = start;
        value = 0;
        return false;
    }

    /// <summary>ASCII letters, with whitespace around them.</summary>
    private static bool Name(Cursor input, out string name)
    {
        var start = input.Position;
        input.SkipSpace();
        name = input.Take(char.IsAsciiLetter);
        if (name.Length > 0)
        {
            input.SkipSpace();
            return true;
        }

        input.Position = start;
        return false;
    }

    private enum SpecifierKind
    {
        All,
        Point,
        Range,
        NamedRange,
    }

    private enum RootKind
    {
        Plain,
        Period,
        NamedPoint,
    }

    private readonly record struct Spec(SpecifierKind Kind, uint From, uint To, string? FromName, string? ToName);

    private readonly record struct Root(RootKind Kind, Spec Specifier, uint Step, string? Name);

    /// <summary>One field's bounds and, for months and days of week, its names.</summary>
    private sealed record Unit(uint Min, uint Max, Func<string, uint?>? Names)
    {
        private bool InRange(uint ordinal) => ordinal >= Min && ordinal <= Max;

        private uint? Named(string name) => Names?.Invoke(name);

        /// <summary>Whether every ordinal <paramref name="specifier"/> names is in range.</summary>
        private bool Accepts(Spec specifier) => specifier.Kind switch
        {
            SpecifierKind.All => true,
            SpecifierKind.Point => InRange(specifier.From),
            SpecifierKind.Range => InRange(specifier.From) && InRange(specifier.To) && specifier.From <= specifier.To,
            SpecifierKind.NamedRange => Named(specifier.FromName!) is { } from && Named(specifier.ToName!) is { } to
                && InRange(from) && InRange(to) && from <= to,
            _ => false,
        };

        internal bool Accepts(Root root) => root.Kind switch
        {
            RootKind.Plain => Accepts(root.Specifier),
            RootKind.Period => root.Step >= 1 && root.Step <= Max && Accepts(root.Specifier),
            RootKind.NamedPoint => Named(root.Name!) is { } ordinal && InRange(ordinal),
            _ => false,
        };
    }

    /// <summary>A position in the expression that parsers move forward and reset when an alternative fails.</summary>
    private sealed class Cursor(string text)
    {
        internal int Position { get; set; }

        internal bool AtEnd => Position == text.Length;

        internal bool Literal(string literal)
        {
            if (Position + literal.Length > text.Length || string.CompareOrdinal(text, Position, literal, 0, literal.Length) != 0)
            {
                return false;
            }

            Position += literal.Length;
            return true;
        }

        internal string Take(Func<char, bool> accepts)
        {
            var start = Position;
            while (Position < text.Length && accepts(text[Position]))
            {
                Position++;
            }

            return text[start..Position];
        }

        /// <summary>Spaces, tabs, carriage returns and line feeds: the whitespace Tron's parser skips.</summary>
        internal void SkipSpace() => Take(c => c is ' ' or '\t' or '\r' or '\n');
    }
}
