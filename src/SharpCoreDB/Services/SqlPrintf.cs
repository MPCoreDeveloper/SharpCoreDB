// <copyright file="SqlPrintf.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Globalization;
using System.Text;

/// <summary>
/// SQLite's <c>printf(format, …)</c> (and its alias <c>format</c>): the C conversions <c>%d %i %u %f %e %E %g %G
/// %x %X %o %c %s %%</c>, SQLite's own <c>%q %Q %w %z</c>, the flags <c>- + space 0 # , !</c>, a width and a precision
/// (either may be <c>*</c>, read from the next argument) and the <c>l</c>/<c>ll</c> length modifiers, which change
/// nothing. A missing argument is 0 for a number and empty text for a string. A conversion SQLite does not know makes
/// the whole result NULL, as in SQLite.
/// <para>
/// A real is rounded as SQLite rounds it: from its exact decimal value, half away from zero, to at most 16 significant
/// digits (26 with <c>!</c>); the digits past that print as zeros.
/// </para>
/// </summary>
internal static class SqlPrintf
{
    private const int MaxSignificantDigits = 16;
    private const int MaxSignificantDigitsAlternate = 26;

    /// <summary>Formats the arguments as SQLite's <c>printf</c> does.</summary>
    /// <param name="args">The evaluated arguments: the format first. <c>null</c> is SQL NULL.</param>
    /// <returns>The text, or <c>null</c> when there is no format, the format is NULL or names an unknown conversion.</returns>
    internal static string? Format(object?[] args)
    {
        if (args.Length == 0 || args[0] is null)
        {
            return null;
        }

        var format = SqlScalarExpression.ToText(args[0]);
        var output = new StringBuilder(format.Length + 16);
        int next = 1;

        int i = 0;
        while (i < format.Length)
        {
            int percent = format.IndexOf('%', i);
            if (percent < 0)
            {
                output.Append(format, i, format.Length - i);
                break;
            }

            output.Append(format, i, percent - i);
            if (percent + 1 >= format.Length)
            {
                output.Append('%');   // a lone '%' at the end is text
                break;
            }

            var spec = new Spec();
            int conversion = ReadSpec(format, percent + 1, args, ref next, ref spec);
            if (conversion >= format.Length || !Convert(format[conversion], spec, args, ref next, output))
            {
                return null;   // the format ended inside a conversion, or names one SQLite does not know
            }

            i = conversion + 1;
        }

        return output.ToString();
    }

    private struct Spec
    {
        public bool LeftAlign;
        public bool Plus;
        public bool Space;
        public bool ZeroPad;
        public bool Alternate;
        public bool Thousands;
        public bool Alternate2;
        public int Width;
        public int Precision;   // -1: none given
    }

    /// <summary>Reads the flags, width, precision and length modifiers; returns the index of the conversion.</summary>
    private static int ReadSpec(string format, int i, object?[] args, ref int next, ref Spec spec)
    {
        spec.Precision = -1;
        while (i < format.Length && SetFlag(format[i], ref spec))
        {
            i++;
        }

        i = ReadWidth(format, i, args, ref next, ref spec);
        i = ReadPrecision(format, i, args, ref next, ref spec);
        while (i < format.Length && format[i] == 'l')
        {
            i++;
        }

        return i;
    }

    private static bool SetFlag(char c, ref Spec spec)
    {
        switch (c)
        {
            case '-': spec.LeftAlign = true; return true;
            case '+': spec.Plus = true; return true;
            case ' ': spec.Space = true; return true;
            case '0': spec.ZeroPad = true; return true;
            case '#': spec.Alternate = true; return true;
            case ',': spec.Thousands = true; return true;
            case '!': spec.Alternate2 = true; return true;
            default: return false;
        }
    }

    private static int ReadWidth(string format, int i, object?[] args, ref int next, ref Spec spec)
    {
        if (i < format.Length && format[i] == '*')
        {
            long width = SqlScalarExpression.ToInteger(NextArg(args, ref next));
            if (width < 0)
            {
                spec.LeftAlign = true;
                width = -width;
            }

            spec.Width = (int)Math.Min(width, int.MaxValue);
            return i + 1;
        }

        return ReadNumber(format, i, out spec.Width);
    }

    private static int ReadPrecision(string format, int i, object?[] args, ref int next, ref Spec spec)
    {
        if (i >= format.Length || format[i] != '.')
        {
            return i;
        }

        i++;
        if (i < format.Length && format[i] == '*')
        {
            long precision = SqlScalarExpression.ToInteger(NextArg(args, ref next));
            spec.Precision = (int)Math.Clamp(precision < 0 ? -precision : precision, 0, int.MaxValue);
            return i + 1;
        }

        return ReadNumber(format, i, out spec.Precision);
    }

    private static int ReadNumber(string format, int i, out int value)
    {
        long number = 0;
        while (i < format.Length && char.IsAsciiDigit(format[i]))
        {
            number = Math.Min((number * 10) + (format[i] - '0'), int.MaxValue);
            i++;
        }

        value = (int)number;
        return i;
    }

    private static object? NextArg(object?[] args, ref int next) => next < args.Length ? args[next++] : null;

    private static bool Convert(char conversion, Spec spec, object?[] args, ref int next, StringBuilder output)
    {
        switch (conversion)
        {
            case '%':
                output.Append('%');
                return true;
            case 'n':
                return true;
            case 'd' or 'i':
                Pad(output, FormatSigned(SqlScalarExpression.ToInteger(NextArg(args, ref next)), spec), spec, numeric: true);
                return true;
            case 'u' or 'x' or 'X' or 'o' or 'p':
                Pad(output, FormatUnsigned(conversion, SqlScalarExpression.ToInteger(NextArg(args, ref next)), spec), spec, numeric: true);
                return true;
            case 'f' or 'e' or 'E' or 'g' or 'G':
                Pad(output, FormatReal(conversion, SqlScalarExpression.ToReal(NextArg(args, ref next)), spec), spec, numeric: true);
                return true;
            case 'c':
                Pad(output, FormatChar(NextArg(args, ref next), spec), spec, numeric: false);
                return true;
            case 's' or 'z' or 'q' or 'Q' or 'w':
                Pad(output, FormatText(conversion, NextArg(args, ref next), spec), spec, numeric: false);
                return true;
            default:
                return false;
        }
    }

    // ── Integers ────────────────────────────────────────────────────────────────────────────────

    private static string FormatSigned(long value, Spec spec)
    {
        var digits = value == long.MinValue
            ? "9223372036854775808"
            : Math.Abs(value).ToString(CultureInfo.InvariantCulture);
        digits = MinimumDigits(digits, spec.Precision);
        if (spec.Thousands)
        {
            digits = GroupThousands(digits);
        }

        return SignPrefix(value < 0, spec) + digits;
    }

    private static string FormatUnsigned(char conversion, long value, Spec spec)
    {
        ulong bits = unchecked((ulong)value);
        var (digits, prefix) = conversion switch
        {
            'x' => (bits.ToString("x", CultureInfo.InvariantCulture), spec.Alternate && bits != 0 ? "0x" : string.Empty),
            'X' or 'p' => (bits.ToString("X", CultureInfo.InvariantCulture), spec.Alternate && bits != 0 ? "0X" : string.Empty),
            'o' => (ToOctal(bits), spec.Alternate && bits != 0 ? "0" : string.Empty),
            _ => (bits.ToString(CultureInfo.InvariantCulture), string.Empty),
        };

        digits = MinimumDigits(digits, spec.Precision);
        if (spec.Thousands && conversion == 'u')
        {
            digits = GroupThousands(digits);
        }

        return prefix + digits;
    }

    private static string ToOctal(ulong value)
    {
        if (value == 0)
        {
            return "0";
        }

        Span<char> buffer = stackalloc char[22];
        int at = buffer.Length;
        while (value != 0)
        {
            buffer[--at] = (char)('0' + (int)(value & 7));
            value >>= 3;
        }

        return new string(buffer[at..]);
    }

    private static string MinimumDigits(string digits, int precision)
        => precision > digits.Length ? new string('0', precision - digits.Length) + digits : digits;

    private static string SignPrefix(bool negative, Spec spec)
    {
        if (negative)
        {
            return "-";
        }

        if (spec.Plus)
        {
            return "+";
        }

        return spec.Space ? " " : string.Empty;
    }

    private static string GroupThousands(string digits)
    {
        if (digits.Length <= 3)
        {
            return digits;
        }

        var sb = new StringBuilder(digits.Length + (digits.Length / 3));
        int lead = digits.Length % 3;
        if (lead > 0)
        {
            sb.Append(digits, 0, lead);
        }

        for (int i = lead; i < digits.Length; i += 3)
        {
            if (sb.Length > 0)
            {
                sb.Append(',');
            }

            sb.Append(digits, i, 3);
        }

        return sb.ToString();
    }

    // ── Reals ───────────────────────────────────────────────────────────────────────────────────

    private static string FormatReal(char conversion, double value, Spec spec)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        bool negative = value < 0;
        if (double.IsInfinity(value))
        {
            return SignPrefix(negative, spec) + "Inf";
        }

        int precision = spec.Precision < 0 ? 6 : spec.Precision;
        int maxDigits = spec.Alternate2 ? MaxSignificantDigitsAlternate : MaxSignificantDigits;
        var exact = ExactDigits(Math.Abs(value));

        string body = conversion switch
        {
            'f' => FixedBody(exact, precision, maxDigits, spec),
            'e' or 'E' => ExponentBody(exact, precision, maxDigits, spec, conversion == 'E'),
            _ => GeneralBody(exact, precision == 0 ? 1 : precision, maxDigits, spec, conversion == 'G'),
        };

        // A negative value keeps its sign when it rounds to zero (-0.00); -0.0 is not negative and prints none.
        return SignPrefix(negative, spec) + body;
    }

    /// <summary>The exact decimal digits of a non-negative finite value (to 40 places) and its decimal exponent.</summary>
    private readonly record struct Digits(string Text, int Exponent)
    {
        public bool IsZero => Text.Length == 0;
    }

    private static Digits ExactDigits(double value)
    {
        if (value == 0)
        {
            return new Digits(string.Empty, 0);
        }

        // "E39" prints the exact binary value's first 40 significant digits: d.ddd…E±x.
        var text = value.ToString("E39", CultureInfo.InvariantCulture);
        int e = text.IndexOf('E');
        int exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var digits = string.Concat(text.AsSpan(0, 1), text.AsSpan(2, e - 2)).TrimEnd('0');
        return new Digits(digits, exponent);
    }

    /// <summary>
    /// Rounds the digits half away from zero to <paramref name="count"/> significant digits (none or fewer when the
    /// position falls before the first digit). The result keeps its exponent, one higher when the rounding carried.
    /// </summary>
    private static Digits Round(Digits value, int count)
    {
        if (value.IsZero || count >= value.Text.Length)
        {
            return value;
        }

        if (count < 0)
        {
            return new Digits(string.Empty, 0);
        }

        bool up = value.Text[count] >= '5';
        if (!up)
        {
            return new Digits(value.Text[..count].TrimEnd('0'), value.Exponent);
        }

        var chars = value.Text[..count].ToCharArray();
        int at = chars.Length - 1;
        while (at >= 0 && chars[at] == '9')
        {
            chars[at--] = '0';
        }

        if (at < 0)
        {
            return new Digits(("1" + new string(chars)).TrimEnd('0'), value.Exponent + 1);
        }

        chars[at]++;
        return new Digits(new string(chars).TrimEnd('0'), value.Exponent);
    }

    /// <summary>The <paramref name="k"/>th significant digit, counted from 0; '0' past the last.</summary>
    private static char MantissaDigit(Digits value, int k) => k < value.Text.Length ? value.Text[k] : '0';

    /// <summary>Appends the digits at decimal positions <paramref name="from"/> down to <paramref name="to"/>.</summary>
    private static StringBuilder AppendDigits(StringBuilder sb, Digits value, int from, int to)
    {
        for (int p = from; p >= to; p--)
        {
            sb.Append(DigitAt(value, p));
        }

        return sb;
    }

    /// <summary>The digit at decimal position <paramref name="exponent"/> (1 for tens, 0 for units, -1 for tenths).</summary>
    private static char DigitAt(Digits value, int exponent)
    {
        int index = value.Exponent - exponent;
        return index >= 0 && index < value.Text.Length ? value.Text[index] : '0';
    }

    private static string FixedBody(Digits exact, int precision, int maxDigits, Spec spec)
    {
        var rounded = Round(exact, Math.Min(exact.Exponent + 1 + precision, maxDigits));
        var sb = new StringBuilder();

        var integer = AppendDigits(new StringBuilder(), rounded, Math.Max(rounded.Exponent, 0), 0).ToString();
        sb.Append(spec.Thousands ? GroupThousands(integer) : integer);

        var fraction = AppendDigits(new StringBuilder(precision), rounded, -1, -precision);
        AppendFraction(sb, fraction, spec, trimZeros: spec.Alternate2);
        return sb.ToString();
    }

    private static string ExponentBody(Digits exact, int precision, int maxDigits, Spec spec, bool upper)
    {
        var rounded = Round(exact, Math.Min(precision + 1, maxDigits));
        var sb = new StringBuilder();
        sb.Append(MantissaDigit(rounded, 0));

        var fraction = new StringBuilder(precision);
        for (int k = 1; k <= precision; k++)
        {
            fraction.Append(MantissaDigit(rounded, k));
        }

        AppendFraction(sb, fraction, spec, trimZeros: spec.Alternate2);
        AppendExponent(sb, rounded.IsZero ? 0 : rounded.Exponent, upper);
        return sb.ToString();
    }

    private static string GeneralBody(Digits exact, int precision, int maxDigits, Spec spec, bool upper)
    {
        var rounded = Round(exact, Math.Min(precision, maxDigits));
        int exponent = rounded.IsZero ? 0 : rounded.Exponent;
        var sb = new StringBuilder();
        bool trim = !spec.Alternate;

        if (exponent < -4 || exponent >= precision)
        {
            sb.Append(MantissaDigit(rounded, 0));
            var fraction = new StringBuilder(precision);
            for (int k = 1; k < precision; k++)
            {
                fraction.Append(MantissaDigit(rounded, k));
            }

            AppendFraction(sb, fraction, spec, trim);
            AppendExponent(sb, exponent, upper);
            return sb.ToString();
        }

        int decimals = precision - 1 - exponent;
        AppendDigits(sb, rounded, Math.Max(exponent, 0), 0);
        var digits = AppendDigits(new StringBuilder(Math.Max(decimals, 0)), rounded, -1, -decimals);
        AppendFraction(sb, digits, spec, trim);
        return sb.ToString();
    }

    private static void AppendFraction(StringBuilder sb, StringBuilder fraction, Spec spec, bool trimZeros)
    {
        var text = fraction.ToString();
        if (trimZeros)
        {
            text = text.TrimEnd('0');
            if (spec.Alternate2 && text.Length == 0)
            {
                text = "0";   // '!' keeps one digit after the point
            }
        }

        if (text.Length > 0)
        {
            sb.Append('.').Append(text);
        }
        else if (spec.Alternate)
        {
            sb.Append('.');   // '#' keeps the point
        }
    }

    private static void AppendExponent(StringBuilder sb, int exponent, bool upper)
    {
        sb.Append(upper ? 'E' : 'e').Append(exponent < 0 ? '-' : '+');
        sb.Append(Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture));
    }

    // ── Text ────────────────────────────────────────────────────────────────────────────────────

    private static string FormatChar(object? value, Spec spec)
    {
        var text = value is null ? string.Empty : SqlScalarExpression.ToText(value);
        string one;
        if (text.Length == 0)
        {
            one = "\0";
        }
        else
        {
            one = char.IsHighSurrogate(text[0]) && text.Length > 1 ? text[..2] : text[..1];
        }

        int repeat = spec.Precision > 1 ? spec.Precision : 1;
        return repeat == 1 ? one : new StringBuilder(one.Length * repeat).Insert(0, one, repeat).ToString();
    }

    private static string? FormatText(char conversion, object? value, Spec spec)
    {
        if (value is null)
        {
            return conversion switch
            {
                'q' => "(NULL)",
                'Q' => "NULL",
                _ => string.Empty,
            };
        }

        // A blob is read as text up to its first NUL byte, as C reads a string.
        var text = SqlScalarExpression.ToText(value);
        int nul = text.IndexOf('\0');
        if (nul >= 0)
        {
            text = text[..nul];
        }

        if (spec.Precision >= 0)
        {
            text = spec.Alternate2 ? TakeCharacters(text, spec.Precision) : TakeBytes(text, spec.Precision);
        }

        return conversion switch
        {
            'q' => text.Replace("'", "''", StringComparison.Ordinal),
            'Q' => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
            'w' => text.Replace("\"", "\"\"", StringComparison.Ordinal),
            _ => text,
        };
    }

    /// <summary>The longest prefix of whole characters that fits in <paramref name="bytes"/> UTF-8 bytes.</summary>
    private static string TakeBytes(string text, int bytes)
    {
        int used = 0;
        int i = 0;
        while (i < text.Length)
        {
            int width = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(text.AsSpan(i, width));
            if (used + size > bytes)
            {
                break;
            }

            used += size;
            i += width;
        }

        return text[..i];
    }

    private static string TakeCharacters(string text, int count)
    {
        int i = 0;
        for (int taken = 0; taken < count && i < text.Length; taken++)
        {
            i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
        }

        return text[..i];
    }

    // ── Width ───────────────────────────────────────────────────────────────────────────────────

    private static void Pad(StringBuilder output, string? text, Spec spec, bool numeric)
    {
        text ??= string.Empty;
        int padding = spec.Width - text.Length;
        if (padding <= 0)
        {
            output.Append(text);
            return;
        }

        // SQLite pads a number with zeros when '0' is given, even with '-'.
        if (numeric && spec.ZeroPad && text.Length > 0)
        {
            // Zeros go after the sign and the 0x prefix: -0003.14, +0042, 0x00ff.
            int lead = text[0] is '-' or '+' or ' ' ? 1 : 0;
            if (text.Length > lead + 1 && text[lead] == '0' && text[lead + 1] is 'x' or 'X')
            {
                lead += 2;
            }

            if (!text.AsSpan(lead).StartsWith("Inf") && !text.Equals("NaN", StringComparison.Ordinal))
            {
                output.Append(text, 0, lead).Append('0', padding).Append(text, lead, text.Length - lead);
                return;
            }
        }

        if (spec.LeftAlign)
        {
            output.Append(text).Append(' ', padding);
            return;
        }

        output.Append(' ', padding).Append(text);
    }
}
