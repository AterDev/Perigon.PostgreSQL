using Perigon.PostgreSQL;
using Perigon.PostgreSQL.Expressions;

namespace Perigon.PostgreSQL.Tests.Sql;

public sealed class ArraySqlTests
{
    [Fact]
    public void List_contains_uses_one_parameter_after_update_values()
    {
        using var db = new TestDbContext();
        var ids = Enumerable.Range(1, 1000).ToList();

        var sql = db.RichUsers.Where(u => ids.Contains(u.Id))
            .ToUpdateSql(s => s.Set(u => u.Age, 21).Set(u => u.Status, "active"));

        Assert.Contains("SET \"age\" = $1, \"status\" = $2 WHERE e.\"id\" = ANY($3)", sql.CommandText);
        Assert.Collection(sql.Parameters,
            p => Assert.Equal(21, p.Value),
            p => Assert.Equal("active", p.Value),
            p => Assert.Same(ids, p.Value));
    }

    [Fact]
    public void List_contains_after_projection_preserves_inner_parameters()
    {
        using var db = new TestDbContext();
        List<int> ids = [3, 5];

        var sql = db.RichUsers.Where(u => u.Age > 18)
            .Select(u => new { u.Id })
            .Where(x => ids.Contains(x.Id))
            .ToSql();

        Assert.Contains("WHERE p.\"Id\" = ANY($2)", sql.CommandText);
        Assert.Collection(sql.Parameters,
            p => Assert.Equal(18, p.Value),
            p => Assert.Same(ids, p.Value));
    }

    [Fact]
    public void List_contains_on_aggregate_translates_to_having()
    {
        using var db = new TestDbContext();
        List<long> counts = [2, 4];

        var sql = db.RichUsers.GroupBy(u => u.Status)
            .Select(g => new { Count = g.LongCount() })
            .Where(x => counts.Contains(x.Count))
            .ToSql();

        Assert.Contains("HAVING count(*) = ANY($1)", sql.CommandText);
        Assert.Same(counts, Assert.Single(sql.Parameters).Value);
    }

    [Fact]
    public void Negated_array_contains_after_group_projection_uses_one_parameter()
    {
        using var db = new TestDbContext();
        long[] counts = [1000];

        var sql = db.RichUsers.GroupBy(u => u.Status)
            .Select(g => new { Count = g.LongCount() })
            .Where(x => !counts.Contains(x.Count))
            .OrderBy(x => x.Count)
            .ToSql();

        Assert.Contains("WHERE NOT (g.\"Count\" = ANY($1))", sql.CommandText);
        Assert.Same(counts, Assert.Single(sql.Parameters).Value);
    }

    [Fact]
    public void Empty_list_contains_is_parameterized()
    {
        using var db = new TestDbContext();
        List<int> ids = [];

        var sql = db.RichUsers.Where(u => ids.Contains(u.Id)).ToQuerySql();

        Assert.Contains("e.\"id\" = ANY($1)", sql.CommandText);
        Assert.Same(ids, Assert.Single(sql.Parameters).Value);
    }

    [Fact]
    public void List_contains_with_custom_comparer_is_not_silently_translated()
    {
        using var db = new TestDbContext();
        List<string> names = ["Alice"];

        Assert.Throws<UnsupportedQueryExpressionException>(() =>
            db.RichUsers.Where(u => names.Contains(u.UserName, StringComparer.OrdinalIgnoreCase)).ToQuerySql());
    }

    [Fact]
    public void Null_list_contains_is_rejected()
    {
        using var db = new TestDbContext();
        List<int>? ids = null;

        Assert.Throws<UnsupportedQueryExpressionException>(() =>
            db.RichUsers.Where(u => ids!.Contains(u.Id)).ToQuerySql());
    }

    [Fact]
    public void ContainsAll_translates_to_contains_operator()
    {
        using var db = new TestDbContext();
        var tags = new[] { "postgres", "aot" };

        var sql = db.RichUsers.Where(u => u.Tags!.ContainsAll(tags)).ToQuerySql();

        Assert.Contains("e.\"tags\" @> $1", sql.CommandText);
        Assert.Same(tags, sql.Parameters[0].Value);
    }

    [Fact]
    public void IsContainedBy_translates_to_contained_by_operator()
    {
        using var db = new TestDbContext();
        var tags = new[] { "postgres", "aot", "orm" };

        var sql = db.RichUsers.Where(u => u.Tags!.IsContainedBy(tags)).ToQuerySql();

        Assert.Contains("e.\"tags\" <@ $1", sql.CommandText);
    }

    [Fact]
    public void Length_translates_to_cardinality()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers.Where(u => u.Tags!.Length > 0).ToQuerySql();

        Assert.Contains("cardinality(e.\"tags\") > $1", sql.CommandText);
        Assert.Equal(0, sql.Parameters[0].Value);
    }

    [Fact]
    public void Empty_parameter_array_is_still_parameterized()
    {
        using var db = new TestDbContext();
        var ids = Array.Empty<int>();

        var sql = db.RichUsers.Where(u => ids.Contains(u.Id)).ToQuerySql();

        Assert.Contains("e.\"id\" = ANY($1)", sql.CommandText);
        Assert.Same(ids, sql.Parameters[0].Value);
    }

    [Fact]
    public void Array_any_without_predicate_checks_cardinality()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers.Where(u => u.Tags!.Any()).ToQuerySql();

        Assert.Contains("cardinality(e.\"tags\") > 0", sql.CommandText);
        Assert.Empty(sql.Parameters);
    }

    [Fact]
    public void Array_any_equality_predicate_translates_to_any_operator()
    {
        using var db = new TestDbContext();
        var tag = "postgres";

        var sql = db.RichUsers.Where(u => u.Tags!.Any(t => t == tag)).ToQuerySql();

        Assert.Contains("$1 = ANY(e.\"tags\")", sql.CommandText);
        Assert.Equal(tag, sql.Parameters[0].Value);
    }

    [Fact]
    public void Array_any_string_contains_translates_to_unnest_exists()
    {
        using var db = new TestDbContext();
        var search = "post";

        var sql = db.RichUsers.Where(u => u.Tags!.Any(tag => tag.Contains(search))).ToQuerySql();

        Assert.Contains("EXISTS (SELECT 1 FROM unnest(e.\"tags\") AS p(\"value\") WHERE p.\"value\" LIKE $1 ESCAPE '\\')", sql.CommandText);
        Assert.Equal("%post%", sql.Parameters[0].Value);
    }

    [Fact]
    public void Array_any_string_starts_and_ends_with_translate_to_like()
    {
        using var db = new TestDbContext();
        var value = "_tag";

        var startsWith = db.RichUsers.Where(u => u.Tags!.Any(tag => tag.StartsWith(value))).ToQuerySql();
        var endsWith = db.RichUsers.Where(u => u.Tags!.Any(tag => tag.EndsWith(value))).ToQuerySql();

        Assert.Contains("LIKE $1 ESCAPE '\\'", startsWith.CommandText);
        Assert.Equal("\\_tag%", startsWith.Parameters[0].Value);
        Assert.Contains("LIKE $1 ESCAPE '\\'", endsWith.CommandText);
        Assert.Equal("%\\_tag", endsWith.Parameters[0].Value);
    }

    [Fact]
    public void Array_any_string_contains_empty_value_is_parameterized()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers.Where(u => u.Tags!.Any(tag => tag.Contains(""))).ToQuerySql();

        Assert.Contains("LIKE $1 ESCAPE '\\'", sql.CommandText);
        Assert.Equal("%%", sql.Parameters[0].Value);
    }

    [Fact]
    public void Array_all_equality_predicate_translates_to_not_exists_unnest()
    {
        using var db = new TestDbContext();
        var tag = "postgres";

        var sql = db.RichUsers.Where(u => u.Tags!.All(t => t == tag)).ToQuerySql();

        Assert.Contains("e.\"tags\" IS NOT NULL", sql.CommandText);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM unnest(e.\"tags\") AS p(\"value\") WHERE p.\"value\" IS DISTINCT FROM $1)", sql.CommandText);
        Assert.Equal(tag, sql.Parameters[0].Value);
    }
}
