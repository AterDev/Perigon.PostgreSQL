using System.Linq.Expressions;
using Perigon.PostgreSQL.Sql;

namespace Perigon.PostgreSQL.Expressions;

internal sealed partial class SqlExpressionTranslator
{
    internal static bool IsTemporalExpression(Expression expression) => expression switch
    {
        MethodCallExpression call => IsDateOnlyMethod(call) || IsTimeOnlyMethod(call),
        MemberExpression member => member.Member.DeclaringType == typeof(DateOnly) || member.Member.DeclaringType == typeof(TimeOnly),
        NewExpression creation => creation.Type == typeof(DateOnly) || creation.Type == typeof(TimeOnly),
        BinaryExpression binary => IsTimeDifference(binary) || IsTemporalExpression(binary.Left) || IsTemporalExpression(binary.Right),
        UnaryExpression unary => IsTemporalExpression(unary.Operand),
        _ => false
    };

    private static bool IsDateOnlyMethod(MethodCallExpression call) =>
        call.Method.DeclaringType == typeof(DateOnly) ||
        (call.Object?.Type == typeof(DateOnly) && call.Method.Name == nameof(DateOnly.ToString));

    protected override Expression VisitNew(NewExpression node)
    {
        if (node.Type == typeof(TimeOnly))
        {
            _sql.Push(TranslateTimeConstructor(node));
            return node;
        }

        if (node.Type == typeof(DateOnly) && node.Arguments.Count == 3)
        {
            _sql.Push($"make_date({TranslateScalar(node.Arguments[0])}, {TranslateScalar(node.Arguments[1])}, {TranslateScalar(node.Arguments[2])})");
            return node;
        }

        throw new UnsupportedQueryExpressionException($"Constructor '{node}' is not supported in SQL translation.");
    }

    private string TranslateDatePart(MemberExpression member)
    {
        var date = TranslateScalar(member.Expression!);
        var part = member.Member.Name switch
        {
            nameof(DateOnly.Year) => "year",
            nameof(DateOnly.Month) => "month",
            nameof(DateOnly.Day) => "day",
            nameof(DateOnly.DayOfWeek) => "dow",
            nameof(DateOnly.DayOfYear) => "doy",
            nameof(DateOnly.DayNumber) => null,
            _ => throw new UnsupportedQueryExpressionException($"Unsupported DateOnly member '{member.Member.Name}'.")
        };
        return part is null ? $"({date} - DATE '0001-01-01')" : $"extract({part} from {date})::int";
    }

    private string TranslateDateMethod(MethodCallExpression call)
    {
        var date = call.Object is null ? null : TranslateScalar(call.Object);
        string Argument() => TranslateScalar(call.Arguments[0]);
        return call.Method.Name switch
        {
            nameof(DateOnly.AddDays) => $"({date} + {Argument()})",
            nameof(DateOnly.AddMonths) => $"({date} + make_interval(months => {Argument()}))::date",
            nameof(DateOnly.AddYears) => $"({date} + make_interval(years => {Argument()}))::date",
            nameof(DateOnly.FromDayNumber) => $"(DATE '0001-01-01' + {Argument()})",
            nameof(DateOnly.FromDateTime) => TranslateFromTimestamp(call.Arguments[0], typeof(DateOnly)),
            nameof(DateOnly.ToDateTime) when call.Arguments.Count == 1 => $"({date} + {Argument()})",
            nameof(DateOnly.ToString) when call.Arguments.Count == 0 => $"({date})::text",
            nameof(DateOnly.Equals) when call.Arguments[0].Type == typeof(DateOnly) => $"({date} = {Argument()})",
            nameof(DateOnly.CompareTo) when call.Arguments[0].Type == typeof(DateOnly) => $"sign({date} - {Argument()})::int",
            _ => throw new UnsupportedQueryExpressionException($"Unsupported DateOnly method '{call.Method}'.")
        };
    }

    private string TranslateFromTimestamp(Expression source, Type target)
    {
        var cast = target == typeof(DateOnly) ? "date" : "time";
        if (source is MethodCallExpression call && call.Method.DeclaringType == typeof(DateOnly))
            return $"({TranslateScalar(source)})::{cast}";

        var timestamp = source;
        if (source is MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } value })
            source = value;

        if (source is MemberExpression { Expression: ParameterExpression parameter } member)
        {
            var sql = TranslateScalar(timestamp);
            var model = parameter == _entityParameter ? _model : _correlatedAliases?[parameter].Model;
            var type = model?.GetColumn(member.Member.Name).TypeName;
            return PostgresTypeMapper.IsTimestampWithoutTimeZone(type)
                ? $"({sql})::{cast}"
                : $"({sql} AT TIME ZONE 'UTC')::{cast}";
        }

        // A captured DateTime already has the caller's calendar value, regardless of Kind.
        if (ExpressionValueReader.Read(timestamp) is DateTime captured)
            return _parameters.Add(target == typeof(DateOnly) ? DateOnly.FromDateTime(captured) : TimeOnly.FromDateTime(captured));
        throw new UnsupportedQueryExpressionException($"Cannot translate {target.Name}.FromDateTime({timestamp}).");
    }
}
