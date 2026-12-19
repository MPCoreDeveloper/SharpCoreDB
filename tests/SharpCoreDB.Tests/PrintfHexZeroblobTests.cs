// <copyright file="PrintfHexZeroblobTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// SQLite's <c>printf</c> (and its alias <c>format</c>), <c>hex</c> and <c>zeroblob</c>, which were refused with
/// "no such function". Each expected value is SQLite 3.53's, on both storages: the conversions, flags, widths and
/// precisions of <c>printf</c>, its rounding of reals (half away from zero, from the exact value, to at most 16
/// significant digits), a missing argument, an unknown conversion (NULL), and the functions applied to table rows.
/// </summary>
public sealed class PrintfHexZeroblobTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public PrintfHexZeroblobTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_PrintfHexZeroblobTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_PrintfHexZeroblobTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>An expression and the value SQLite gives <c>SELECT expression</c>; NULL is written "NULL".</summary>
    private static readonly Dictionary<string, string> Expressions = new()
    {
        ["printf('%q', NULL)"] = "(NULL)",
        ["printf('%Q', NULL)"] = "NULL",
        ["printf('%Q', 'a''b')"] = "'a''b'",
        ["printf('%w', 'a\"b')"] = "a\"\"b",
        ["printf('%z', 'abc')"] = "abc",
        ["printf('%y', 5)"] = "NULL",
        ["printf('abc%')"] = "abc%",
        ["printf('%5')"] = "NULL",
        ["printf(NULL)"] = "NULL",
        ["printf('%d', '12abc')"] = "12",
        ["printf('%d', 3.9)"] = "3",
        ["printf('%d', -3.9)"] = "-3",
        ["printf('%x', -1)"] = "ffffffffffffffff",
        ["printf('%+d', 5)"] = "+5",
        ["printf('% d', 5)"] = " 5",
        ["printf('%#x', 255)"] = "0xff",
        ["printf('%#o', 8)"] = "010",
        ["printf('%*d', 5, 42)"] = "   42",
        ["printf('%-*d|', 5, 42)"] = "42   |",
        ["printf('%*d|', -5, 42)"] = "42   |",
        ["printf('%.*f', 2, 3.14159)"] = "3.14",
        ["printf('%10.3e', 12345.678)"] = " 1.235e+04",
        ["printf('%E', 0.000123)"] = "1.230000E-04",
        ["printf('%g', 100000)"] = "100000",
        ["printf('%g', 1000000)"] = "1e+06",
        ["printf('%g', 123456789)"] = "1.23457e+08",
        ["printf('%G', 1e-10)"] = "1E-10",
        ["printf('%#g', 1.5)"] = "1.50000",
        ["printf('%.2g', 0.000123456)"] = "0.00012",
        ["printf('%g', 0.1)"] = "0.1",
        ["printf('%f', 1e20)"] = "100000000000000000000.000000",
        ["printf('%.0f', 2.5)"] = "3",
        ["printf('%.0f', 3.5)"] = "4",
        ["printf('%.1f', 0.05)"] = "0.1",
        ["printf('%.1f', 0.25)"] = "0.3",
        ["printf('%.2f', 1.005)"] = "1.00",
        ["printf('%s', 1.5)"] = "1.5",
        ["printf('%s', 10)"] = "10",
        ["printf('%d', NULL)"] = "0",
        ["printf('%f', NULL)"] = "0.000000",
        ["printf('%f', 'abc')"] = "0.000000",
        ["printf('%c', 65)"] = "6",
        ["printf('%5c|', 'x')"] = "    x|",
        ["printf('%.2c', 'x')"] = "xx",
        ["printf('%,d', -1234)"] = "-1,234",
        ["printf('%,d', 123)"] = "123",
        ["printf('%,.2f', 1234567.891)"] = "1,234,567.89",
        ["printf('%u', -5)"] = "18446744073709551611",
        ["printf('%lld', 5)"] = "5",
        ["printf('%ld', 5)"] = "5",
        ["printf('%s %s', 'a')"] = "a ",
        ["printf('%d %d', 1, 2, 3)"] = "1 2",
        ["printf('%5s|', 'abcdefgh')"] = "abcdefgh|",
        ["printf('%-8.3s|', 'abcdefgh')"] = "abc     |",
        ["printf('%08.2f', -3.14159)"] = "-0003.14",
        ["printf('%+.1e', 0)"] = "+0.0e+00",
        ["printf('%e', 0)"] = "0.000000e+00",
        ["printf('%g', 0)"] = "0",
        ["printf('%f', -0.0)"] = "0.000000",
        ["printf('%d', 9223372036854775807)"] = "9223372036854775807",
        ["printf('%x', 3.7)"] = "3",
        ["printf('%o', -1)"] = "1777777777777777777777",
        ["printf('%p', 255)"] = "FF",
        ["printf('%n')"] = "",
        ["printf('%i', '0x10')"] = "0",
        ["printf('%!.3f', 1.5)"] = "1.5",
        ["printf('%.20f', 0.1)"] = "0.10000000000000000000",
        ["printf('%.3s', 'héllo')"] = "hé",
        ["printf('%5s|', 'héllo')"] = "héllo|",
        ["printf('%g', 1e100)"] = "1e+100",
        ["printf('%.15g', 0.1)"] = "0.1",
        ["printf('%.17g', 0.1)"] = "0.1",
        ["printf('%e', 1e-300)"] = "1.000000e-300",
        ["printf('%10d|', -42)"] = "       -42|",
        ["printf('%-010d|', 42)"] = "0000000042|",
        ["printf('%+05d', 42)"] = "+0042",
        ["printf('%.5d', 42)"] = "00042",
        ["printf('%8.5d|', -42)"] = "  -00042|",
        ["printf('%%d', 5)"] = "%d",
        ["printf('%d', 1e30)"] = "9223372036854775807",
        ["printf('%d', -1e30)"] = "-9223372036854775808",
        ["format('%s', 'x')"] = "x",
        ["printf(5)"] = "5",
        ["printf('%s', zeroblob(2))"] = "",
        ["printf('%T', 1)"] = "NULL",
        ["printf('% .2f', 3.14159)"] = " 3.14",
        ["printf('%-+6d|', 3)"] = "+3    |",
        ["printf('%#.0f', 3)"] = "3.",
        ["printf('%#.3g', 1)"] = "1.00",
        ["printf('%.0e', 12345)"] = "1e+04",
        ["printf('%#.0e', 12345)"] = "1.e+04",
        ["printf('%.3d', 'x')"] = "000",
        ["printf('%c', 'é')"] = "é",
        ["printf('%5.1f|', 9.96)"] = " 10.0|",
        ["printf('%.0f', 0.5)"] = "1",
        ["printf('%.0f', 1.5)"] = "2",
        ["printf('%.3f', 2.0005)"] = "2.001",
        ["printf('%.1f', 1e-5)"] = "0.0",
        ["printf('%g', 2.5e-5)"] = "2.5e-05",
        ["printf('%g', 1234567)"] = "1.23457e+06",
        ["printf('%.10g', 1234567)"] = "1234567",
        ["printf('%g', 0.00001234)"] = "1.234e-05",
        ["printf('%f', 123.456)"] = "123.456000",
        ["printf('%.2f', -0.001)"] = "-0.00",
        ["printf('%5.2f|', 3.14159)"] = " 3.14|",
        ["printf('%-8.2f|', 3.14159)"] = "3.14    |",
        ["printf('%010.3f', 3.14159)"] = "000003.142",
        ["printf('%.3e', 9.9996)"] = "1.000e+01",
        ["printf('%g', 9.9999999)"] = "10",
        ["printf('%g', 999999.5)"] = "1e+06",
        ["printf('%.3g', 99.95)"] = "100",
        ["printf('%f', 0.000001)"] = "0.000001",
        ["printf('%f', 0.0000004)"] = "0.000000",
        ["printf('%.15f', 1.1)"] = "1.100000000000000",
        ["printf('%.16f', 1.1)"] = "1.1000000000000000",
        ["printf('%.17f', 1.1)"] = "1.10000000000000000",
        ["printf('%f', 1e300)"] = "1000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000.000000",
        ["printf('%e', 123)"] = "1.230000e+02",
        ["printf('%x', 0)"] = "0",
        ["printf('%#x', 0)"] = "0",
        ["printf('%o', 0)"] = "0",
        ["printf('%,d', 1000)"] = "1,000",
        ["printf('%,d', 0)"] = "0",
        ["printf('%,f', 1234.5)"] = "1,234.500000",
        ["printf('%d%%', 50)"] = "50%",
        ["printf('%s-%s-%s', 1, 2.5, 'x')"] = "1-2.5-x",
        ["printf('[%10.4f]', 3.14159265)"] = "[    3.1416]",
        ["printf('[%-10.4f]', 3.14159265)"] = "[3.1416    ]",
        ["printf('%e', 1.5e-7)"] = "1.500000e-07",
        ["printf('%g', 1e-5)"] = "1e-05",
        ["printf('%g', 0.0001)"] = "0.0001",
        ["printf('%G', 1e20)"] = "1E+20",
        ["printf('%.0g', 0.5)"] = "0.5",
        ["printf('%q', 'x')"] = "x",
        ["printf('%.2q', 'it''s')"] = "it",
        ["printf('%5Q|', 'a')"] = "  'a'|",
        ["printf('%d', '  42')"] = "42",
        ["printf('%d', '-7x')"] = "-7",
        ["printf('%f', '3.5abc')"] = "3.500000",
        ["printf('%s', NULL)"] = "",
        ["printf('%5s|', NULL)"] = "     |",
        ["printf('%.3f', 1e-10)"] = "0.000",
        ["printf('%f', 2.675)"] = "2.675000",
        ["printf('%.2f', 2.675)"] = "2.67",
        ["printf('%.2f', 0.125)"] = "0.13",
        ["printf('%.2f', 0.375)"] = "0.38",
        ["printf('%.1f', 0.45)"] = "0.5",
        ["printf('%.1f', 0.35)"] = "0.3",
        ["printf('%.4f', 1.00005)"] = "1.0001",
        ["hex('abc')"] = "616263",
        ["hex(255)"] = "323535",
        ["hex(NULL)"] = "",
        ["hex(1.5)"] = "312E35",
        ["hex('')"] = "",
        ["hex(zeroblob(3))"] = "000000",
        ["hex(zeroblob(0))"] = "",
        ["hex(zeroblob(-1))"] = "",
        ["typeof(zeroblob(NULL))"] = "blob",
        ["length(zeroblob(NULL))"] = "0",
        ["hex(zeroblob('3'))"] = "000000",
        ["hex(zeroblob(2.7))"] = "0000",
        ["hex(-1)"] = "2D31",
        ["hex('é')"] = "C3A9",
        ["quote(zeroblob(2))"] = "X'0000'",
        ["typeof(hex(NULL))"] = "text",
        ["typeof(printf('%s',NULL))"] = "text",
        ["typeof(printf(NULL))"] = "null",
        ["length(zeroblob(4))"] = "4",
        ["typeof(zeroblob(2))"] = "blob",
        ["upper(hex('z'))"] = "7A",
        ["hex(upper('ab')) || 'x'"] = "4142x",
        ["printf()"] = "NULL",
        ["printf('%d')"] = "0",
        ["printf('%s')"] = "",
        ["printf('%f')"] = "0.000000",
    };

    public static TheoryData<string, bool> ExpressionCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var expression in Expressions.Keys)
        {
            data.Add(expression, false);
            data.Add(expression, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ExpressionCases))]
    public void ExecuteQuery_Function_AnswersAsSqlite(string expression, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal([Expressions[expression]], Rows(db, $"SELECT {expression}"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("hex(1, 2)", false)]
    [InlineData("hex(1, 2)", true)]
    [InlineData("hex()", false)]
    [InlineData("hex()", true)]
    [InlineData("zeroblob()", false)]
    [InlineData("zeroblob()", true)]
    public void ExecuteQuery_WrongArgumentCount_IsRefusedAsSqlite(string expression, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var error = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery($"SELECT {expression}"));
            Assert.Contains("wrong number of arguments", error.GetBaseException().Message, StringComparison.Ordinal);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("SELECT printf('%5d|%.2f|%s', a, r, s) FROM t", "   42|3.14|it's", false)]
    [InlineData("SELECT printf('%5d|%.2f|%s', a, r, s) FROM t", "   42|3.14|it's", true)]
    [InlineData("SELECT printf('%q', s) FROM t", "it''s", false)]
    [InlineData("SELECT printf('%q', s) FROM t", "it''s", true)]
    [InlineData("SELECT hex(s) || '/' || hex(a) || '/' || hex(r) FROM t", "69742773/3432/332E3134313539", false)]
    [InlineData("SELECT hex(s) || '/' || hex(a) || '/' || hex(r) FROM t", "69742773/3432/332E3134313539", true)]
    [InlineData("SELECT length(zeroblob(a)) FROM t", "42", false)]
    [InlineData("SELECT length(zeroblob(a)) FROM t", "42", true)]
    [InlineData("SELECT format('%-6s|', s) FROM t", "it's  |", false)]
    [InlineData("SELECT format('%-6s|', s) FROM t", "it's  |", true)]
    [InlineData("SELECT s FROM t WHERE printf('%d', a) = '42'", "it's", false)]
    [InlineData("SELECT s FROM t WHERE printf('%d', a) = '42'", "it's", true)]
    [InlineData("SELECT s FROM t WHERE hex(s) = '69742773'", "it's", false)]
    [InlineData("SELECT s FROM t WHERE hex(s) = '69742773'", "it's", true)]
    [InlineData("SELECT COUNT(*) FROM t WHERE length(zeroblob(a)) = a", "1", false)]
    [InlineData("SELECT COUNT(*) FROM t WHERE length(zeroblob(a)) = a", "1", true)]
    [InlineData("SELECT printf('%s=%d', s, a) FROM t GROUP BY s", "it's=42", false)]
    [InlineData("SELECT printf('%s=%d', s, a) FROM t GROUP BY s", "it's=42", true)]
    public void ExecuteQuery_FunctionOverRows_AnswersAsSqlite(string sql, string expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER, r REAL, s TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (42, 3.14159, 'it''s')");

            Assert.Equal([expected], Rows(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_Zeroblob_IsABlobOfZeroBytes()
    {
        var db = Open(singleFile: false);
        try
        {
            var value = db.ExecuteQuery("SELECT zeroblob(3) AS z").Single()["z"];

            Assert.Equal(new byte[3], Assert.IsType<byte[]>(value));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static IEnumerable<string> Rows(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)));

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
