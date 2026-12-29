using Perigon.PostgreSQL.Expressions;

namespace Perigon.PostgreSQL.Tests.Sql;

public sealed class TimeOnlySqlTests
{
    [Fact]
    public void TimeOnly_projection_and_grouping_use_bound_parameters()
    {
        using var db = new TestDbContext();
        var sql = db.DateOnlyTimeOnlyRows.Select(x => new
        {
            x.RequiredTime.Ticks,
            x.RequiredTime.Nanosecond,
            Text = x.RequiredTime.ToString(),
            Compared = x.RequiredTime.CompareTo(TimeOnly.MinValue),
            Equal = x.RequiredTime.Equals(TimeOnly.MaxValue),
            Shifted = x.RequiredTime.Add(TimeSpan.FromSeconds(90))
        }).ToSql();
        Assert.Contains("extract(epoch from e.\"required_time\") * 10000000", sql.CommandText);
        Assert.Contains("::int * 0", sql.CommandText);
        Assert.Contains("::text", sql.CommandText);
        Assert.Contains("sign(extract(epoch", sql.CommandText);
        Assert.Contains("e.\"required_time\" = $2", sql.CommandText);
        Assert.Contains("$3 * INTERVAL '1 second'", sql.CommandText);
        Assert.Equal(TimeOnly.MinValue, sql.Parameters[0].Value);
        Assert.Equal(TimeOnly.MaxValue, sql.Parameters[1].Value);

        var grouped = db.DateOnlyTimeOnlyRows.GroupBy(x => x.RequiredTime.AddHours(1).Hour)
            .Select(g => new { Hour = g.Key, Count = g.Count() }).ToSql();
        Assert.Contains("GROUP BY extract(hour from (e.\"required_time\" + $1 * INTERVAL '1 hour'))::int", grouped.CommandText);
        Assert.Equal(1d, Assert.Single(grouped.Parameters).Value);
    }

    [Fact]
    public void TimeOnly_members_are_translated_to_time_parts()
    {
        using var db = new TestDbContext();

        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.RequiredTime.Hour == 14
                && row.RequiredTime.Minute == 25
                && row.RequiredTime.Second == 36
                && row.RequiredTime.Millisecond == 123
                && row.RequiredTime.Microsecond == 456)
            .ToQuerySql();

        Assert.Contains("extract(hour from e.\"required_time\")::int", sql.CommandText);
        Assert.Contains("extract(minute from e.\"required_time\")::int", sql.CommandText);
        Assert.Contains("floor(extract(second from e.\"required_time\"))::int", sql.CommandText);
        Assert.Contains("floor(extract(milliseconds from e.\"required_time\"))::int % 1000", sql.CommandText);
        Assert.Contains("extract(microseconds from e.\"required_time\")::int % 1000", sql.CommandText);
        Assert.Equal([14, 25, 36, 123, 456], sql.Parameters.Select(p => p.Value).ToArray());
    }

    [Fact]
    public void TimeOnly_arithmetic_is_translated_for_projection_and_filtering()
    {
        using var db = new TestDbContext();
        var increment = TimeSpan.FromMinutes(90);
        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.RequiredTime.AddHours(2).AddMinutes(30) == new TimeOnly(16, 55, 36, 123, 456)
                && row.RequiredTime.Add(increment) >= new TimeOnly(16, 0))
            .Select(row => new
            {
                AddedHours = row.RequiredTime.AddHours(2),
                AddedMinutes = row.RequiredTime.AddMinutes(30),
                AddedSpan = row.RequiredTime.Add(increment)
            })
            .ToSql();

        Assert.Contains("+ $1 * INTERVAL '1 hour'", sql.CommandText);
        Assert.Contains("+ $2 * INTERVAL '1 minute'", sql.CommandText);
        Assert.Contains("e.\"required_time\" + $3", sql.CommandText);
        Assert.Equal([2d, 30d, increment, 2d, 30d, 16, 55, 36, 123, 456, increment, 16, 0],
            sql.Parameters.Select(p => p.Value).ToArray());
    }

    [Fact]
    public void TimeOnly_conversions_are_translated()
    {
        using var db = new TestDbContext();
        var timestamp = new DateTime(2026, 2, 3, 14, 25, 36, 123, DateTimeKind.Utc).AddTicks(4560);
        var span = TimeSpan.FromHours(14) + TimeSpan.FromMinutes(25) + TimeSpan.FromSeconds(36);

        var sql = db.DateOnlyTimeOnlyRows
            .Select(row => new
            {
                FromDateTime = TimeOnly.FromDateTime(timestamp),
                FromTimeSpan = TimeOnly.FromTimeSpan(span),
                ToTimeSpan = row.RequiredTime.ToTimeSpan()
            })
            .ToSql();

        Assert.Contains("$1", sql.CommandText);
        Assert.Contains("$2", sql.CommandText);
        Assert.Contains("e.\"required_time\"", sql.CommandText);
        Assert.Equal(TimeOnly.FromDateTime(timestamp), sql.Parameters[0].Value);
        Assert.Equal(TimeOnly.FromTimeSpan(span), sql.Parameters[1].Value);
    }

    [Fact]
    public void FromTimeSpan_rejects_a_captured_full_day_instead_of_wrapping()
    {
        using var db = new TestDbContext();
        var invalid = TimeSpan.FromDays(1);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            db.DateOnlyTimeOnlyRows.Select(x => TimeOnly.FromTimeSpan(invalid)).ToSql());
    }

    [Fact]
    public void TimeOnly_is_between_supports_normal_and_cross_midnight_ranges()
    {
        using var db = new TestDbContext();
        var start = new TimeOnly(9, 0);
        var end = new TimeOnly(17, 0);
        var overnightStart = new TimeOnly(22, 0);
        var overnightEnd = new TimeOnly(2, 0);

        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.RequiredTime.IsBetween(start, end)
                || row.RequiredTime.IsBetween(overnightStart, overnightEnd))
            .ToQuerySql();

        Assert.Contains("CASE WHEN $3 > $4 THEN (e.\"required_time\" >= $3 OR e.\"required_time\" < $4)", sql.CommandText);
        Assert.Contains("ELSE (e.\"required_time\" >= $1 AND e.\"required_time\" < $2)", sql.CommandText);
        Assert.Equal([start, end, overnightStart, overnightEnd], sql.Parameters.Select(p => p.Value).ToArray());
    }

    [Fact]
    public void TimeOnly_difference_is_translated_as_time_span_arithmetic()
    {
        using var db = new TestDbContext();
        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.RequiredTime - new TimeOnly(12, 0) >= TimeSpan.Zero)
            .ToQuerySql();

        Assert.Contains("TIME '00:00' + (e.\"required_time\" - make_time($1, $2, 0))", sql.CommandText);
        Assert.Equal([12, 0, TimeSpan.Zero], sql.Parameters.Select(p => p.Value).ToArray());
    }

    [Fact]
    public void Nullable_TimeOnly_supports_value_and_null_semantics()
    {
        using var db = new TestDbContext();
        var noon = new TimeOnly(12, 0);
        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.OptionalTime.HasValue
                && row.OptionalTime!.Value.AddHours(1) > noon)
            .ToQuerySql();

        Assert.Contains("e.\"optional_time\" IS NOT NULL", sql.CommandText);
        Assert.Contains("optional_time", sql.CommandText);
        Assert.Equal([1d, noon], sql.Parameters.Select(p => p.Value).ToArray());

        var nullSql = db.DateOnlyTimeOnlyRows
            .Where(row => row.OptionalTime == null)
            .ToQuerySql();
        Assert.Contains("e.\"optional_time\" IS NULL", nullSql.CommandText);
        Assert.Empty(nullSql.Parameters);
    }

    [Fact]
    public void Formatted_TimeOnly_strings_are_rejected_instead_of_evaluated_client_side()
    {
        using var db = new TestDbContext();

        Assert.Throws<UnsupportedQueryExpressionException>(() =>
            db.DateOnlyTimeOnlyRows.Select(row => row.RequiredTime.ToString("HH:mm")).ToSql());
    }
}
