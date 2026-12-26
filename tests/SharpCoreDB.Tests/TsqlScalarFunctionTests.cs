// <copyright file="TsqlScalarFunctionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// T-SQL scalar functions (spec 013 FR-10, issue #942): the string group (CHARINDEX, PATINDEX, STUFF, REPLICATE,
/// SPACE, LEFT, RIGHT, LEN with SQL Server's trailing-blank rule, DATALENGTH, QUOTENAME), the date group (DATEPART,
/// DATENAME, DATEFROMPARTS, DATETIMEFROMPARTS, EOMONTH, ISDATE) and the @@ system variables. Every expected value in
/// this file was read from a live SQL Server 2022 run of the same SELECT.
/// </summary>
public sealed class TsqlScalarFunctionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StringFunctions_AnswerAsSqlServerDoes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            // SQL Server 2022: 3|2|0|0|0|aXef|ababab|ab|ef|3|[abc]
            Assert.Equal(
                ["3|2|0|0|0|aXef|ababab|ab|ef|3|[abc]"],
                Text(db.ExecuteQuery(
                    "SELECT LEN('abc  ') AS l, CHARINDEX('b', 'abc') AS ci, CHARINDEX('x', 'abc') AS cx, " +
                    "CHARINDEX('', 'abc') AS ce, CHARINDEX('b', 'abc', 3) AS cs, STUFF('abcdef', 2, 3, 'X') AS st, " +
                    "REPLICATE('ab', 3) AS rp, LEFT('abcdef', 2) AS lf, RIGHT('abcdef', 2) AS rt, " +
                    "DATALENGTH('abc') AS dl, QUOTENAME('abc') AS qn"),
                    "l", "ci", "cx", "ce", "cs", "st", "rp", "lf", "rt", "dl", "qn"));

            // PATINDEX, all verified on SQL Server 2022: 2|0|1|0|0|3 — SQL Server anchors the pattern to the end of
            // the text, so '%b' does not match 'abc' (it does not end in b) while '%b%' does.
            Assert.Equal(
                ["2|0|1|0|0|3"],
                Text(db.ExecuteQuery(
                    "SELECT PATINDEX('%b%', 'abc') AS p1, PATINDEX('%z%', 'abc') AS p2, PATINDEX('_b_', 'abc') AS p3, " +
                    "PATINDEX('%b', 'abc') AS p4, PATINDEX('c%', 'abc') AS p5, PATINDEX('%c', 'abc') AS p6"),
                    "p1", "p2", "p3", "p4", "p5", "p6"));

            // SPACE(3) is three blanks; LEN of it is 0 because LEN ignores trailing blanks.
            Assert.Equal(["0"], Text(db.ExecuteQuery("SELECT LEN(SPACE(3)) AS l"), "l"));
            Assert.Equal(["4"], Text(db.ExecuteQuery("SELECT LEN(SPACE(3) + 'x') AS l"), "l"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DateFunctions_AnswerAsSqlServerDoes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            // SQL Server 2022: 2026|12|26|4|360|7|52
            Assert.Equal(
                ["2026|12|26|4|360|7|52"],
                Text(db.ExecuteQuery(
                    "SELECT DATEPART(year, '2026-12-26') AS y, DATEPART(month, '2026-12-26') AS m, " +
                    "DATEPART(day, '2026-12-26') AS d, DATEPART(quarter, '2026-12-26') AS q, " +
                    "DATEPART(dayofyear, '2026-12-26') AS dy, DATEPART(weekday, '2026-12-26') AS wd, " +
                    "DATEPART(week, '2026-12-26') AS wk"),
                    "y", "m", "d", "q", "dy", "wd", "wk"));

            // DATENAME: December|Saturday
            Assert.Equal(
                ["December|Saturday"],
                Text(db.ExecuteQuery(
                    "SELECT DATENAME(month, '2026-12-26') AS mn, DATENAME(weekday, '2026-12-26') AS wd"),
                    "mn", "wd"));

            // DATEFROMPARTS / DATETIMEFROMPARTS read back through DATEPART: 2026|12|26|10|11|12
            Assert.Equal(
                ["2026|12|26|10|11|12"],
                Text(db.ExecuteQuery(
                    "SELECT DATEPART(year, DATEFROMPARTS(2026, 12, 26)) AS y, " +
                    "DATEPART(month, DATEFROMPARTS(2026, 12, 26)) AS m, " +
                    "DATEPART(day, DATEFROMPARTS(2026, 12, 26)) AS d, " +
                    "DATEPART(hour, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0)) AS h, " +
                    "DATEPART(minute, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0)) AS mi, " +
                    "DATEPART(second, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0)) AS s"),
                    "y", "m", "d", "h", "mi", "s"));

            // EOMONTH: 31|31|2 (December, January, and the month after January — February) and ISDATE: 1|0
            Assert.Equal(
                ["31|31|2"],
                Text(db.ExecuteQuery(
                    "SELECT DATEPART(day, EOMONTH('2026-12-10')) AS d1, DATEPART(day, EOMONTH('2026-01-31')) AS d2, " +
                    "DATEPART(month, EOMONTH('2026-01-31', 1)) AS m"),
                    "d1", "d2", "m"));

            Assert.Equal(
                ["1|0"],
                Text(db.ExecuteQuery("SELECT ISDATE('2026-12-26') AS a, ISDATE('nope') AS b"), "a", "b"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertStyles_AndTryCast_AnswerAsSqlServerDoes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            // Verified on SQL Server 2022 with a datetime source: 120|126|112|23|101.
            Assert.Equal(
                ["2026-12-26 10:11:12|2026-12-26T10:11:12|20261226|2026-12-26|12/26/2026"],
                Text(db.ExecuteQuery(
                    "SELECT CONVERT(VARCHAR, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0), 120) AS s120, " +
                    "CONVERT(VARCHAR, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0), 126) AS s126, " +
                    "CONVERT(VARCHAR, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0), 112) AS s112, " +
                    "CONVERT(VARCHAR, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0), 23) AS s23, " +
                    "CONVERT(VARCHAR, DATETIMEFROMPARTS(2026, 12, 26, 10, 11, 12, 0), 101) AS s101"),
                    "s120", "s126", "s112", "s23", "s101"));

            // A text source passes through: SQL Server ignores the style when the value is a string (verified).
            Assert.Equal(
                ["2026-12-26 10:11:12"],
                Text(db.ExecuteQuery("SELECT CONVERT(VARCHAR, '2026-12-26 10:11:12', 120) AS s"), "s"));

            // TRY_CAST / TRY_CONVERT answer NULL where the plain cast fails: SQL Server 2022 gives NULL|NULL|42|42.
            Assert.Equal(
                ["NULL|NULL|42|42"],
                Text(db.ExecuteQuery(
                    "SELECT TRY_CAST('x' AS INT) AS t1, TRY_CONVERT(INT, 'x') AS t2, " +
                    "TRY_CAST('42' AS INT) AS t3, TRY_CONVERT(INT, '42') AS t4"),
                    "t1", "t2", "t3", "t4"));

            // An unknown style code is refused by name.
            var ex = Assert.ThrowsAny<Exception>(
                () => db.ExecuteQuery("SELECT CONVERT(VARCHAR, DATETIMEFROMPARTS(2026, 12, 26, 0, 0, 0, 0), 777) AS s"));
            Assert.Contains("777", ex.Message, StringComparison.Ordinal);
            Assert.Contains("T-SQL profile", ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SystemVariables_AnswerUnderTsql(bool singleFile)
    {
        Run(singleFile, db =>
        {
            Assert.Equal(["0"], Text(db.ExecuteQuery("SELECT @@TRANCOUNT AS c"), "c"));

            db.ExecuteSQL("BEGIN TRAN");
            try
            {
                Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT @@TRANCOUNT AS c"), "c"));
            }
            finally
            {
                db.ExecuteSQL("ROLLBACK");
            }

            Assert.Equal(["0"], Text(db.ExecuteQuery("SELECT @@TRANCOUNT AS c"), "c"));

            var row = db.ExecuteQuery("SELECT @@VERSION AS v, @@SERVERNAME AS s, @@SPID AS p, @@ERROR AS e").Single();
            Assert.Contains("Microsoft SQL Server", Convert.ToString(row["v"]) ?? string.Empty, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(row["s"])));
            Assert.Equal("1", Convert.ToString(row["p"], System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("0", Convert.ToString(row["e"], System.Globalization.CultureInfo.InvariantCulture));
        });
    }

    private static void Run(bool singleFile, Action<IDatabase> body)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlFuncs", "tsqlfuncs");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            body(db);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string[] Text(
        System.Collections.Generic.IEnumerable<System.Collections.Generic.Dictionary<string, object>> rows,
        params string[] columns)
    {
        var list = new System.Collections.Generic.List<string>();
        foreach (var row in rows)
        {
            list.Add(string.Join('|', columns.Select(column => row[column] is null or DBNull
                ? "NULL"
                : Convert.ToString(row[column], System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")));
        }

        return [.. list];
    }
}
