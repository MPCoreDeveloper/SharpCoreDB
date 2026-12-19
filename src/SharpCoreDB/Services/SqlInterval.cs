// <copyright file="SqlInterval.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Globalization;
using System.Text;

/// <summary>
/// An ANSI SQL interval value: a number of months (years convert to 12 months) plus a time span. Used by
/// <c>INTERVAL '1' DAY</c> and by temporal arithmetic (<c>DATE '2024-01-31' + INTERVAL '1' DAY</c>); renders as an
/// ISO 8601 duration (<c>P1D</c>, <c>PT1H</c>, <c>P1Y2M</c>).
/// </summary>
internal readonly struct SqlInterval : IEquatable<SqlInterval>
{
    public SqlInterval(int months, TimeSpan time)
    {
        Months = months;
        Time = time;
    }

    public int Months { get; }

    public TimeSpan Time { get; }

    public bool IsZero => Months == 0 && Time == TimeSpan.Zero;

    /// <summary>Parses the payload and unit of an <c>INTERVAL 'n' UNIT</c> literal (YEAR/MONTH/DAY/HOUR/MINUTE/SECOND).</summary>
    /// <param name="valueText">The quoted payload, without quotes.</param>
    /// <param name="unitText">The unit keyword, singular or plural.</param>
    /// <param name="interval">The parsed interval.</param>
    /// <returns><see langword="true"/> when the payload is a number and the unit is one of the six standard units.</returns>
    public static bool TryParse(string valueText, string unitText, out SqlInterval interval)
    {
        interval = default;
        var unit = unitText.Trim().ToUpperInvariant();
        if (unit.EndsWith('S'))
        {
            unit = unit[..^1];
        }

        if (!decimal.TryParse(
                valueText.Trim(),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var amount))
        {
            return false;
        }

        try
        {
            return TryCreate(amount, unit, out interval);
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool TryCreate(decimal amount, string unit, out SqlInterval interval)
    {
        interval = default;
        switch (unit)
        {
            case "YEAR" when amount == decimal.Truncate(amount) && amount >= int.MinValue / 12 && amount <= int.MaxValue / 12:
                interval = new SqlInterval((int)amount * 12, TimeSpan.Zero);
                return true;
            case "MONTH" when amount == decimal.Truncate(amount) && amount >= int.MinValue && amount <= int.MaxValue:
                interval = new SqlInterval((int)amount, TimeSpan.Zero);
                return true;
            case "DAY":
                interval = new SqlInterval(0, TimeSpan.FromDays((double)amount));
                return true;
            case "HOUR":
                interval = new SqlInterval(0, TimeSpan.FromHours((double)amount));
                return true;
            case "MINUTE":
                interval = new SqlInterval(0, TimeSpan.FromMinutes((double)amount));
                return true;
            case "SECOND":
                interval = new SqlInterval(0, TimeSpan.FromSeconds((double)amount));
                return true;
            default:
                return false;
        }
    }

    public SqlInterval Negate() => new(-Months, -Time);

    public SqlInterval Add(SqlInterval other) => new(Months + other.Months, Time + other.Time);

    /// <summary>Adds this interval to a date/timestamp; months first (clamping end of month), then the time span.</summary>
    public DateTime AddTo(DateTime value)
    {
        var shifted = Months != 0 ? value.AddMonths(Months) : value;
        return shifted + Time;
    }

    public DateTime SubtractFrom(DateTime value) => Negate().AddTo(value);

    public bool Equals(SqlInterval other) => Months == other.Months && Time == other.Time;

    public override bool Equals(object? obj) => obj is SqlInterval other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Months, Time);

    public static bool operator ==(SqlInterval left, SqlInterval right) => left.Equals(right);

    public static bool operator !=(SqlInterval left, SqlInterval right) => !left.Equals(right);

    /// <summary>The interval as an ISO 8601 duration: <c>P1D</c>, <c>PT1H</c>, <c>P1Y2M3DT4H5M6S</c>, <c>PT0S</c>.</summary>
    public override string ToString()
    {
        bool negative = Months < 0 || Time < TimeSpan.Zero;
        int months = Math.Abs(Months);
        long ticks = Math.Abs(Time.Ticks);
        int years = months / 12;
        int remainingMonths = months % 12;
        int days = (int)(ticks / TimeSpan.TicksPerDay);
        ticks %= TimeSpan.TicksPerDay;
        int hours = (int)(ticks / TimeSpan.TicksPerHour);
        ticks %= TimeSpan.TicksPerHour;
        int minutes = (int)(ticks / TimeSpan.TicksPerMinute);
        ticks %= TimeSpan.TicksPerMinute;
        decimal seconds = (decimal)ticks / TimeSpan.TicksPerSecond;

        var builder = new StringBuilder();
        if (negative)
        {
            builder.Append('-');
        }

        builder.Append('P');
        if (years > 0)
        {
            builder.Append(years.ToString(CultureInfo.InvariantCulture)).Append('Y');
        }

        if (remainingMonths > 0)
        {
            builder.Append(remainingMonths.ToString(CultureInfo.InvariantCulture)).Append('M');
        }

        if (days > 0)
        {
            builder.Append(days.ToString(CultureInfo.InvariantCulture)).Append('D');
        }

        if (hours > 0 || minutes > 0 || seconds > 0)
        {
            builder.Append('T');
            if (hours > 0)
            {
                builder.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('H');
            }

            if (minutes > 0)
            {
                builder.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('M');
            }

            if (seconds > 0)
            {
                builder.Append(seconds.ToString("0.#########", CultureInfo.InvariantCulture)).Append('S');
            }
        }

        if (builder.Length == 1 || (builder.Length == 2 && negative))
        {
            builder.Append("T0S");
        }

        return builder.ToString();
    }
}
