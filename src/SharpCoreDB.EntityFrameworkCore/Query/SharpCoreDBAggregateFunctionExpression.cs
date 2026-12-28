using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using System.Linq.Expressions;
using System.Reflection;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// An aggregate call that carries its own <c>ORDER BY</c> inside the function's parentheses —
/// <c>group_concat(v, ',' ORDER BY id DESC)</c>, the SQLite 3.44 spelling EF Core 11's SQLite provider emits for an
/// ordered <c>string.Join</c>/<c>string.Concat</c> over a grouping (issue #949). EF Core's own
/// <see cref="SqlFunctionExpression"/> cannot hold orderings, hence this custom SQL expression, which
/// <see cref="SharpCoreDBQuerySqlGenerator"/> renders and <see cref="SharpCoreDBSqlNullabilityProcessor"/> visits.
/// </summary>
public class SharpCoreDBAggregateFunctionExpression : SqlExpression
{
    private static ConstructorInfo? _quotingConstructor;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBAggregateFunctionExpression"/> class.
    /// </summary>
    /// <param name="name">The aggregate's SQL name (<c>group_concat</c>).</param>
    /// <param name="arguments">The aggregate's arguments (the value and the separator).</param>
    /// <param name="orderings">The <c>ORDER BY</c> keys rendered inside the call's parentheses.</param>
    /// <param name="nullable">Whether the aggregate can answer NULL.</param>
    /// <param name="argumentsPropagateNullability">For each argument, whether NULL propagates to a NULL result.</param>
    /// <param name="type">The CLR type of the aggregate's result.</param>
    /// <param name="typeMapping">The type mapping of the aggregate's result, or <see langword="null"/>.</param>
    public SharpCoreDBAggregateFunctionExpression(
        string name,
        IReadOnlyList<SqlExpression> arguments,
        IReadOnlyList<OrderingExpression> orderings,
        bool nullable,
        IEnumerable<bool> argumentsPropagateNullability,
        Type type,
        RelationalTypeMapping? typeMapping)
        : base(type, typeMapping)
    {
        Name = name;
        Arguments = arguments.ToList();
        Orderings = orderings;
        IsNullable = nullable;
        ArgumentsPropagateNullability = argumentsPropagateNullability.ToList();
    }

    /// <summary>
    /// Gets the aggregate's SQL name, e.g. <c>group_concat</c>.
    /// </summary>
    public virtual string Name { get; }

    /// <summary>
    /// Gets the aggregate's arguments.
    /// </summary>
    public virtual IReadOnlyList<SqlExpression> Arguments { get; }

    /// <summary>
    /// Gets the orderings rendered inside the call's parentheses as <c>group_concat(value, separator ORDER BY …)</c>.
    /// </summary>
    public virtual IReadOnlyList<OrderingExpression> Orderings { get; }

    /// <summary>
    /// Gets a value indicating whether the aggregate can answer NULL.
    /// </summary>
    public virtual bool IsNullable { get; }

    /// <summary>
    /// Gets, for each argument, whether a <see langword="null"/> value propagates to a <see langword="null"/> result.
    /// </summary>
    public virtual IReadOnlyList<bool> ArgumentsPropagateNullability { get; }

    /// <summary>
    /// Returns a new expression with the given type mapping, or this instance when it already has one.
    /// </summary>
    /// <param name="typeMapping">The type mapping to apply.</param>
    /// <returns>The expression with <paramref name="typeMapping"/>.</returns>
    public virtual SharpCoreDBAggregateFunctionExpression ApplyTypeMapping(RelationalTypeMapping? typeMapping)
        => new(Name, Arguments, Orderings, IsNullable, ArgumentsPropagateNullability, Type, typeMapping ?? TypeMapping);

    /// <summary>
    /// Returns a new expression with the given arguments and orderings, or this instance when nothing changed.
    /// </summary>
    /// <param name="arguments">The new arguments.</param>
    /// <param name="orderings">The new orderings.</param>
    /// <returns>The updated expression.</returns>
    public virtual SharpCoreDBAggregateFunctionExpression Update(
        IReadOnlyList<SqlExpression> arguments,
        IReadOnlyList<OrderingExpression> orderings)
        => (ReferenceEquals(arguments, Arguments) || arguments.SequenceEqual(Arguments))
            && (ReferenceEquals(orderings, Orderings) || orderings.SequenceEqual(Orderings))
                ? this
                : new SharpCoreDBAggregateFunctionExpression(
                    Name,
                    arguments,
                    orderings,
                    IsNullable,
                    ArgumentsPropagateNullability,
                    Type,
                    TypeMapping);

    /// <inheritdoc />
    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        SqlExpression[]? arguments = null;
        for (var i = 0; i < Arguments.Count; i++)
        {
            var visitedArgument = (SqlExpression)visitor.Visit(Arguments[i]);
            if (visitedArgument != Arguments[i] && arguments is null)
            {
                arguments = new SqlExpression[Arguments.Count];
                for (var j = 0; j < i; j++)
                {
                    arguments[j] = Arguments[j];
                }
            }

            arguments?[i] = visitedArgument;
        }

        OrderingExpression[]? orderings = null;
        for (var i = 0; i < Orderings.Count; i++)
        {
            var visitedOrdering = (OrderingExpression)visitor.Visit(Orderings[i]);
            if (visitedOrdering != Orderings[i] && orderings is null)
            {
                orderings = new OrderingExpression[Orderings.Count];
                for (var j = 0; j < i; j++)
                {
                    orderings[j] = Orderings[j];
                }
            }

            orderings?[i] = visitedOrdering;
        }

        return arguments is not null || orderings is not null
            ? Update(arguments ?? Arguments, orderings ?? Orderings)
            : this;
    }

#pragma warning disable EF9100 // RelationalExpressionQuotingUtilities is EF's own way to quote a type mapping.
    /// <inheritdoc />
    public override Expression Quote()
        => Expression.New(
            _quotingConstructor ??= typeof(SharpCoreDBAggregateFunctionExpression).GetConstructor(
            [
                typeof(string),
                typeof(IReadOnlyList<SqlExpression>),
                typeof(IReadOnlyList<OrderingExpression>),
                typeof(bool),
                typeof(IEnumerable<bool>),
                typeof(Type),
                typeof(RelationalTypeMapping),
            ])!,
            Expression.Constant(Name),
            Expression.NewArrayInit(typeof(SqlExpression), Arguments.Select(static a => a.Quote())),
            Expression.NewArrayInit(typeof(OrderingExpression), Orderings.Select(static o => o.Quote())),
            Expression.Constant(IsNullable),
            Expression.NewArrayInit(typeof(bool), ArgumentsPropagateNullability.Select(static n => Expression.Constant(n))),
            Expression.Constant(Type),
            RelationalExpressionQuotingUtilities.QuoteTypeMapping(TypeMapping));
#pragma warning restore EF9100

    /// <inheritdoc />
    protected override void Print(ExpressionPrinter expressionPrinter)
    {
        expressionPrinter.Append(Name);
        expressionPrinter.Append("(");
        expressionPrinter.VisitCollection(Arguments);

        if (Orderings.Count > 0)
        {
            expressionPrinter.Append(" ORDER BY ");
            expressionPrinter.VisitCollection(Orderings);
        }

        expressionPrinter.Append(")");
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is SharpCoreDBAggregateFunctionExpression other && Equals(other);

    private bool Equals(SharpCoreDBAggregateFunctionExpression? other)
        => ReferenceEquals(this, other)
            || (other is not null
                && base.Equals(other)
                && Name == other.Name
                && Arguments.SequenceEqual(other.Arguments)
                && Orderings.SequenceEqual(other.Orderings));

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(base.GetHashCode());
        hash.Add(Name);

        for (var i = 0; i < Arguments.Count; i++)
        {
            hash.Add(Arguments[i]);
        }

        for (var i = 0; i < Orderings.Count; i++)
        {
            hash.Add(Orderings[i]);
        }

        return hash.ToHashCode();
    }
}
