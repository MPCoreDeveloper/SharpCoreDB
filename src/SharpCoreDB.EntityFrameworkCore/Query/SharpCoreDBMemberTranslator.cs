using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using System.Reflection;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Translates member accesses to SharpCoreDB SQL expressions.
/// Supports <see cref="DateTime.Now"/>, <see cref="DateTime.UtcNow"/>, <see cref="string.Length"/>, the
/// <see cref="TimeOnly"/> components and the <see cref="DateTimeOffset"/> parts (issue #948).
/// </summary>
public class SharpCoreDBMemberTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMemberTranslator
{
    /// <summary>
    /// Issue #948: <c>strftime('%H'|'%M'|'%S', t)</c> answers text; the component is an <c>INTEGER</c>.
    /// </summary>
    private static readonly RelationalTypeMapping _integerMapping = new IntTypeMapping("INTEGER");

    /// <summary>Issue #948: <c>TimeSpan.TotalMinutes</c> over the constant zero offset answers a real.</summary>
    private static readonly RelationalTypeMapping _realMapping = new DoubleTypeMapping("REAL");

    /// <summary>
    /// Issue #948: <c>DateTimeOffset.Offset</c> is a <see cref="TimeSpan"/>; the store keeps no offset.
    /// </summary>
    private static readonly RelationalTypeMapping _timeSpanMapping = new TimeSpanTypeMapping("TEXT");

    private readonly ISqlExpressionFactory _sqlExpressionFactory = sqlExpressionFactory
        ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MemberInfo member,
        Type returnType,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        // DateTime.Now => NOW()
        if (member.DeclaringType == typeof(DateTime) && member.Name == nameof(DateTime.Now))
        {
            return _sqlExpressionFactory.Function(
                "NOW", [], nullable: false, argumentsPropagateNullability: [],
                typeof(DateTime));
        }

        // DateTime.UtcNow => NOW()
        if (member.DeclaringType == typeof(DateTime) && member.Name == nameof(DateTime.UtcNow))
        {
            return _sqlExpressionFactory.Function(
                "NOW", [], nullable: false, argumentsPropagateNullability: [],
                typeof(DateTime));
        }

        // string.Length => LENGTH(column)
        if (member.DeclaringType == typeof(string) && member.Name == nameof(string.Length) && instance is not null)
        {
            return _sqlExpressionFactory.Function(
                "LENGTH", [instance], nullable: true, argumentsPropagateNullability: [true],
                typeof(int));
        }

        // Issue #948: the TimeOnly components, as EF Core 11's SQLite provider translates them. The column holds the
        // model's converter text ('HH:mm:ss.fffffff') and the engine's strftime reads a time-only value (SQLite's 2000-
        // 01-01 day), so CAST(strftime('%H'|'%M'|'%S', t) AS INTEGER) answers the hour, minute or second.
        if (instance is not null && member.DeclaringType == typeof(TimeOnly))
        {
            var format = member.Name switch
            {
                nameof(TimeOnly.Hour) => "%H",
                nameof(TimeOnly.Minute) => "%M",
                nameof(TimeOnly.Second) => "%S",
                _ => null,
            };

            if (format is not null)
            {
                return _sqlExpressionFactory.Convert(
                    SharpCoreDBStrftime.Render(_sqlExpressionFactory, format, instance, typeof(string)),
                    typeof(int),
                    _integerMapping);
            }
        }

        // Issue #948: the DateTimeOffset parts. The model's converter writes the UTC instant and nothing else (the
        // offset is a label this store does not keep), so the instant's clock face is the stored value: DateTime and
        // UtcDateTime answer it, LocalDateTime answers it converted to the machine's local time through the engine's
        // 'localtime' modifier, and the offset itself is the constant zero.
        if (instance is not null && member.DeclaringType == typeof(DateTimeOffset))
        {
            if (member.Name is nameof(DateTimeOffset.UtcDateTime) or nameof(DateTimeOffset.DateTime))
            {
                return SharpCoreDBStrftime.Render(
                    _sqlExpressionFactory, SharpCoreDBStrftime.InstantFormat, instance, typeof(DateTime));
            }

            if (member.Name == nameof(DateTimeOffset.LocalDateTime))
            {
                return SharpCoreDBStrftime.Render(
                    _sqlExpressionFactory, SharpCoreDBStrftime.LocalFormat, instance, typeof(DateTime), "localtime");
            }

            if (member.Name == nameof(DateTimeOffset.Offset))
            {
                return _sqlExpressionFactory.Constant(TimeSpan.Zero, _timeSpanMapping);
            }
        }

        // Issue #948: dto.Offset.TotalMinutes. The offset answered above is the constant zero, so its total minutes
        // fold to 0.0; any other TimeSpan has no engine function behind TotalMinutes and stays untranslated.
        if (member.DeclaringType == typeof(TimeSpan) &&
            member.Name == nameof(TimeSpan.TotalMinutes) &&
            instance is SqlConstantExpression { Value: TimeSpan span })
        {
            return _sqlExpressionFactory.Constant(span.TotalMinutes, _realMapping);
        }

        return null;
    }
}
