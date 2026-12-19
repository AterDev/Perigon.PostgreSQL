using Perigon.PostgreSQL;

namespace Perigon.PostgreSQL.Tests.Sql;

public sealed class GroupBySqlTests
{
    [Fact]
    public void GroupBy_count_projection_generates_group_by_sql()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_pages_rows_before_aggregating()
    {
        using var db = new TestDbContext();
        var sql = db.RichUsers.Where(u => u.Age >= 18)
            .OrderBy(u => u.Age).ThenBy(u => u.Id).Skip(1).Take(3)
            .GroupBy(u => u.Status).Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToSql();

        Assert.Contains("FROM (SELECT ", sql.CommandText);
        Assert.Contains("FROM \"rich_users\" AS e WHERE (e.\"age\" >= $1) ORDER BY e.\"age\" ASC, e.\"id\" ASC LIMIT $2 OFFSET $3) AS s GROUP BY s.\"status\"", sql.CommandText);
        Assert.StartsWith("SELECT s.\"status\" AS \"Status\", count(*) AS \"Count\"", sql.CommandText);
        Assert.Equal(new object?[] { 18, 3, 1 }, sql.Parameters.Select(p => p.Value));
        Assert.Equal(new[] { 1, 2, 3 }, sql.Parameters.Select(p => p.Position));
    }

    [Fact]
    public void GroupBy_can_page_rows_and_then_aggregate_results_independently()
    {
        using var db = new TestDbContext();
        var sql = db.RichUsers.Where(u => u.Age >= 18)
            .OrderBy(u => u.Age).ThenBy(u => u.Id).Skip(1).Take(3)
            .GroupBy(u => u.Status).Select(g => new { Status = g.Key, Count = g.LongCount() })
            .Where(g => g.Count > 1).OrderByDescending(g => g.Count).ThenBy(g => g.Status)
            .Skip(2).Take(4).ToSql();

        Assert.Contains("LIMIT $2 OFFSET $3) AS s GROUP BY s.\"status\") AS g WHERE (g.\"Count\" > $4)", sql.CommandText);
        Assert.EndsWith("ORDER BY g.\"Count\" DESC, g.\"Status\" ASC LIMIT $5 OFFSET $6", sql.CommandText);
        Assert.Equal(new object?[] { 18, 3, 1, 1L, 4, 2 }, sql.Parameters.Select(p => p.Value));
        Assert.Equal(Enumerable.Range(1, 6), sql.Parameters.Select(p => p.Position));
    }

    [Fact]
    public void GroupBy_scalar_aggregate_can_page_both_source_and_result()
    {
        using var db = new TestDbContext();
        var sql = db.RichUsers.OrderBy(u => u.Id).Take(3)
            .GroupBy(u => u.Status).Select(g => g.LongCount())
            .Where(count => count > 1).OrderByDescending(count => count)
            .Skip(1).Take(2).ToSql();

        Assert.StartsWith("SELECT * FROM (SELECT count(*) AS \"value\" FROM (SELECT ", sql.CommandText);
        Assert.EndsWith("ORDER BY e.\"id\" ASC LIMIT $1) AS s GROUP BY s.\"status\") AS g WHERE (g.\"value\" > $2) ORDER BY g.\"value\" DESC LIMIT $3 OFFSET $4", sql.CommandText);
        Assert.Equal(new object?[] { 3, 1L, 2, 1 }, sql.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void GroupBy_pages_scalar_projection_with_only_an_inner_offset()
    {
        using var db = new TestDbContext();
        var sql = db.RichUsers.OrderBy(u => u.Id).Skip(2)
            .GroupBy(u => u.Status).Select(g => g.LongCount()).ToSql();

        Assert.StartsWith("SELECT count(*) AS \"value\" FROM (SELECT ", sql.CommandText);
        Assert.EndsWith("ORDER BY e.\"id\" ASC OFFSET $1) AS s GROUP BY s.\"status\"", sql.CommandText);
        Assert.Equal(2, Assert.Single(sql.Parameters).Value);
    }

    [Fact]
    public void GroupBy_preserves_source_where()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .Where(u => u.Age > 18)
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e WHERE (e.\"age\" > $1) GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_sum_min_max_average_projection_generates_aggregate_sql()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new
            {
                Status = g.Key,
                TotalAge = g.Sum(u => u.Age),
                MinAge = g.Min(u => u.Age),
                MaxAge = g.Max(u => u.Age),
                AvgAge = g.Average(u => u.Age)
            })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", sum(e.\"age\") AS \"TotalAge\", min(e.\"age\") AS \"MinAge\", max(e.\"age\") AS \"MaxAge\", avg(e.\"age\") AS \"AvgAge\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_long_count_uses_count_star()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_projection_where_order_and_take_wraps_aggregate_query()
    {
        using var db = new TestDbContext();
        var minCount = 2;

        var sql = db.RichUsers
            .Where(u => u.IsActive)
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), AverageAge = g.Average(u => u.Age) })
            .Where(x => x.Count >= minCount)
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Status)
            .Take(5)
            .ToSql();

        Assert.Equal(
            "SELECT * FROM (SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\", avg(e.\"age\") AS \"AverageAge\" FROM \"rich_users\" AS e WHERE e.\"is_active\" GROUP BY e.\"status\") AS g WHERE (g.\"Count\" >= $1) ORDER BY g.\"Count\" DESC, g.\"Status\" ASC LIMIT $2",
            sql.CommandText);
        Assert.Equal(2, sql.Parameters.Count);
        Assert.Equal(minCount, sql.Parameters[0].Value);
        Assert.Equal(5, sql.Parameters[1].Value);
    }

    [Fact]
    public void GroupBy_projection_where_generates_having_sql()
    {
        using var db = new TestDbContext();
        var minCount = 2;

        var sql = db.RichUsers
            .Where(u => u.IsActive)
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .Where(x => x.Count >= minCount && x.Status != null)
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e WHERE e.\"is_active\" GROUP BY e.\"status\" HAVING ((count(*) >= $1) AND e.\"status\" IS NOT NULL)",
            sql.CommandText);
        Assert.Single(sql.Parameters);
        Assert.Equal(minCount, sql.Parameters[0].Value);
    }

    [Fact]
    public void GroupBy_projection_string_methods_use_exact_translation()
    {
        using var db = new TestDbContext();

        var startsWith = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .Where(x => x.Status!.StartsWith("a"))
            .ToSql();
        var lower = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .Where(x => x.Status!.ToLower() == "active")
            .ToSql();

        Assert.Contains("HAVING e.\"status\" LIKE $1 ESCAPE '\\'", startsWith.CommandText);
        Assert.Equal("a%", startsWith.Parameters[0].Value);
        Assert.Contains("HAVING (lower(e.\"status\") = $1)", lower.CommandText);
        Assert.Equal("active", lower.Parameters[0].Value);
    }

    [Fact]
    public void GroupBy_projection_where_preserves_source_parameters()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .Where(u => u.Age > 18)
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .Where(x => x.Count > 1 && x.Status != null)
            .Skip(1)
            .ToSql();

        Assert.Equal(
            "SELECT * FROM (SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e WHERE (e.\"age\" > $1) GROUP BY e.\"status\") AS g WHERE ((g.\"Count\" > $2) AND g.\"Status\" IS NOT NULL) OFFSET $3",
            sql.CommandText);
        Assert.Equal(3, sql.Parameters.Count);
        Assert.Equal(18, sql.Parameters[0].Value);
        Assert.Equal(1, sql.Parameters[1].Value);
        Assert.Equal(1, sql.Parameters[2].Value);
    }

    [Fact]
    public void GroupBy_projection_where_captured_null_variable_uses_is_null()
    {
        using var db = new TestDbContext();
        string? status = null;

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .Where(x => x.Status == status)
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e GROUP BY e.\"status\" HAVING e.\"status\" IS NULL",
            sql.CommandText);
        Assert.Empty(sql.Parameters);
    }

    [Fact]
    public void GroupBy_projection_where_left_null_constant_uses_is_not_null()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .Where(x => null != x.Status)
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\" FROM \"rich_users\" AS e GROUP BY e.\"status\" HAVING e.\"status\" IS NOT NULL",
            sql.CommandText);
        Assert.Empty(sql.Parameters);
    }

    [Fact]
    public void GroupBy_multiple_keys_generates_multi_column_group_by()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => new { u.Status, u.IsActive })
            .Select(g => new
            {
                g.Key.Status,
                g.Key.IsActive,
                Count = g.Count(),
                AverageAge = g.Average(u => u.Age)
            })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", e.\"is_active\" AS \"IsActive\", count(*) AS \"Count\", avg(e.\"age\") AS \"AverageAge\" FROM \"rich_users\" AS e GROUP BY e.\"status\", e.\"is_active\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_member_init_projection_generates_aggregate_sql()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new StatusAggregateRow
            {
                Status = g.Key,
                Count = g.LongCount(),
                AverageAge = g.Average(u => u.Age)
            })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(*) AS \"Count\", avg(e.\"age\") AS \"AverageAge\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_count_distinct_generates_count_distinct_sql()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new
            {
                Status = g.Key,
                DistinctNames = g.CountDistinct(u => u.UserName),
                DistinctAges = g.LongCountDistinct(u => u.Age)
            })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", count(distinct e.\"user_name\") AS \"DistinctNames\", count(distinct e.\"age\") AS \"DistinctAges\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_array_agg_generates_array_agg_sql()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new
            {
                Status = g.Key,
                Names = g.ArrayAgg(u => u.UserName)
            })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", array_agg(e.\"user_name\") AS \"Names\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    [Fact]
    public void GroupBy_jsonb_agg_generates_jsonb_agg_sql()
    {
        using var db = new TestDbContext();

        var sql = db.RichUsers
            .GroupBy(u => u.Status)
            .Select(g => new
            {
                Status = g.Key,
                Profiles = g.JsonbAgg(u => u.ProfileJson)
            })
            .ToSql();

        Assert.Equal(
            "SELECT e.\"status\" AS \"Status\", jsonb_agg(e.\"profile_json\")::text AS \"Profiles\" FROM \"rich_users\" AS e GROUP BY e.\"status\"",
            sql.CommandText);
    }

    private sealed class StatusAggregateRow
    {
        public string? Status { get; set; }

        public long Count { get; set; }

        public double AverageAge { get; set; }
    }
}
