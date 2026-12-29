using System.Linq.Expressions;

namespace Perigon.PostgreSQL.Expressions;

internal sealed partial class SqlExpressionTranslator
{
    private static bool IsTimeOnlyMethod(MethodCallExpression call) =>
        call.Method.DeclaringType == typeof(TimeOnly) ||
        (call.Object?.Type == typeof(TimeOnly) && call.Method.Name == nameof(TimeOnly.ToString));

    private static bool IsTimeDifference(BinaryExpression node) =>
        node.NodeType == ExpressionType.Subtract &&
        (Nullable.GetUnderlyingType(node.Left.Type) ?? node.Left.Type) == typeof(TimeOnly) &&
        (Nullable.GetUnderlyingType(node.Right.Type) ?? node.Right.Type) == typeof(TimeOnly);

    private string TranslateTimeConstructor(NewExpression node)
    {
        if (node.Arguments.Count == 0)
            return "TIME '00:00'";
        if (node.Arguments.Count == 1)
            return $"(TIME '00:00' + ({TranslateScalar(node.Arguments[0])} / 10) * INTERVAL '1 microsecond')";

        var hour = TranslateScalar(node.Arguments[0]);
        var minute = TranslateScalar(node.Arguments[1]);
        var second = node.Arguments.Count >= 3 ? TranslateScalar(node.Arguments[2]) : "0";
        if (node.Arguments.Count >= 4)
            second += $" + {TranslateScalar(node.Arguments[3])} / 1000.0";
        if (node.Arguments.Count == 5)
            second += $" + {TranslateScalar(node.Arguments[4])} / 1000000.0";
        return $"make_time({hour}, {minute}, {second})";
    }

    private string TranslateTimePart(MemberExpression member)
    {
        var time = TranslateScalar(member.Expression!);
        return member.Member.Name switch
        {
            nameof(TimeOnly.Hour) => $"extract(hour from {time})::int",
            nameof(TimeOnly.Minute) => $"extract(minute from {time})::int",
            nameof(TimeOnly.Second) => $"floor(extract(second from {time}))::int",
            nameof(TimeOnly.Millisecond) => $"(floor(extract(milliseconds from {time}))::int % 1000)",
            nameof(TimeOnly.Microsecond) => $"(extract(microseconds from {time})::int % 1000)",
            // PostgreSQL time has microsecond precision. Preserve NULL for nullable projections.
            nameof(TimeOnly.Nanosecond) => $"(extract(microseconds from {time})::int * 0)",
            nameof(TimeOnly.Ticks) => $"(extract(epoch from {time}) * 10000000)::bigint",
            _ => throw new UnsupportedQueryExpressionException($"Unsupported TimeOnly member '{member.Member.Name}'.")
        };
    }

    private string TranslateTimeMethod(MethodCallExpression call)
    {
        var time = call.Object is null ? null : TranslateScalar(call.Object);
        string Argument() => TranslateScalar(call.Arguments[0]);
        return call.Method.Name switch
        {
            nameof(TimeOnly.AddHours) when call.Arguments.Count == 1 => $"({time} + {Argument()} * INTERVAL '1 hour')",
            nameof(TimeOnly.AddMinutes) when call.Arguments.Count == 1 => $"({time} + {Argument()} * INTERVAL '1 minute')",
            nameof(TimeOnly.Add) when call.Arguments.Count == 1 => $"({time} + {TranslateInterval(call.Arguments[0])})",
            nameof(TimeOnly.FromDateTime) => TranslateFromTimestamp(call.Arguments[0], typeof(TimeOnly)),
            nameof(TimeOnly.FromTimeSpan) => TranslateFromTimeSpan(call.Arguments[0]),
            nameof(TimeOnly.ToTimeSpan) => $"({time} - TIME '00:00')",
            nameof(TimeOnly.IsBetween) => TranslateTimeRange(time!, Argument(), TranslateScalar(call.Arguments[1])),
            nameof(TimeOnly.Equals) when call.Arguments[0].Type == typeof(TimeOnly) => $"({time} = {Argument()})",
            nameof(TimeOnly.CompareTo) when call.Arguments[0].Type == typeof(TimeOnly) => $"sign(extract(epoch from ({time} - {Argument()})))::int",
            nameof(TimeOnly.ToString) when call.Arguments.Count == 0 => $"({time})::text",
            _ => throw new UnsupportedQueryExpressionException($"Unsupported TimeOnly method '{call.Method}'.")
        };
    }

    private string TranslateFromTimeSpan(Expression expression)
    {
        // FromTimeSpan rejects out-of-range input, unlike Add which wraps at midnight.
        if (expression is ConstantExpression or MemberExpression { Expression: ConstantExpression or null }
            && ExpressionValueReader.Read(expression) is TimeSpan captured)
            return _parameters.Add(TimeOnly.FromTimeSpan(captured));

        return $"(TIME '00:00' + {TranslateInterval(expression)})";
    }

    private string TranslateInterval(Expression expression)
    {
        if (expression is not MethodCallExpression { Arguments.Count: 1 } call || call.Method.DeclaringType != typeof(TimeSpan))
            return TranslateScalar(expression);

        var unit = call.Method.Name switch
        {
            nameof(TimeSpan.FromHours) => "hour",
            nameof(TimeSpan.FromMinutes) => "minute",
            nameof(TimeSpan.FromSeconds) => "second",
            nameof(TimeSpan.FromMilliseconds) => "millisecond",
            nameof(TimeSpan.FromMicroseconds) => "microsecond",
            _ => throw new UnsupportedQueryExpressionException($"Unsupported interval method '{call.Method}'.")
        };
        return $"({TranslateScalar(call.Arguments[0])} * INTERVAL '1 {unit}')";
    }

    private static string TranslateTimeRange(string time, string start, string end) =>
        $"(CASE WHEN {start} > {end} THEN ({time} >= {start} OR {time} < {end}) ELSE ({time} >= {start} AND {time} < {end}) END)";
}
