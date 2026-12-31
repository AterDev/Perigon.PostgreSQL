using System.Collections;
using System.Linq.Expressions;
using Perigon.PostgreSQL.Sql;

namespace Perigon.PostgreSQL.Expressions;

internal static class ContainsSqlTranslation
{
    public static bool IsCollectionContains(MethodCallExpression node)
    {
        if (node.Method.Name != nameof(Enumerable.Contains))
        {
            return false;
        }

        var type = node.Method.DeclaringType;
        if (type == typeof(Enumerable) || type == typeof(MemoryExtensions))
        {
            // A custom .NET comparer cannot be represented by PostgreSQL equality.
            return node.Arguments.Count == 2;
        }

        return type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(List<>);
    }

    public static string TranslateLocal(Expression source, string itemSql, ParameterBag parameters)
    {
        var values = ExpressionValueReader.Read(source);
        if (values is not IEnumerable || values is string)
        {
            throw new UnsupportedQueryExpressionException($"Contains source '{source}' must be a collection.");
        }

        // Npgsql binds List<T> directly as a PostgreSQL array, independent of the list length.
        return $"{itemSql} = ANY({parameters.Add(values)})";
    }
}
