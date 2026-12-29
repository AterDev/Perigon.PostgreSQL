using Perigon.PostgreSQL.Tests.Models;
using Perigon.PostgreSQL.Update;

namespace Perigon.PostgreSQL.Tests.Sql;

public sealed class DateOnlyTimeOnlySqlTests
{
    [Fact]
    public void Date_only_projection_uses_postgres_date_operators_and_bound_arguments()
    {
        using var db = new TestDbContext();
        var sql = db.DateOnlyTimeOnlyRows.Select(x => new
        {
            Next = x.RequiredDate.AddMonths(1).AddYears(-1),
            Days = x.RequiredDate.DayNumber - x.OptionalDate!.Value.DayNumber,
            Date = DateOnly.FromDayNumber(700000),
            Timestamp = x.RequiredDate.ToDateTime(x.RequiredTime),
            Morning = x.RequiredDate.ToDateTime(new TimeOnly(9, 30)),
            Weekday = x.RequiredDate.DayOfWeek
        }).ToSql();

        Assert.Contains("make_interval(months => $1)", sql.CommandText);
        Assert.Contains("make_interval(years => $2)", sql.CommandText);
        Assert.Contains("(e.\"required_date\" - e.\"optional_date\")", sql.CommandText);
        Assert.Contains("(DATE '0001-01-01' + $3)", sql.CommandText);
        Assert.Contains("(e.\"required_date\" + e.\"required_time\")", sql.CommandText);
        Assert.Contains("extract(dow from e.\"required_date\")::int", sql.CommandText);
        Assert.Contains("make_time($4, $5, 0)", sql.CommandText);
        Assert.Equal([1, -1, 700000, 9, 30], sql.Parameters.Select(p => p.Value).ToArray());
    }

    [Fact]
    public void Date_only_grouping_reuses_the_same_parameter_in_select_and_group_by()
    {
        using var db = new TestDbContext();
        var sql = db.DateOnlyTimeOnlyRows.GroupBy(x => x.RequiredDate.AddDays(2))
            .Select(g => new { Date = g.Key, Count = g.Count() }).ToSql();
        Assert.Contains("SELECT (e.\"required_date\" + $1)", sql.CommandText);
        Assert.EndsWith("GROUP BY (e.\"required_date\" + $1)", sql.CommandText);
        Assert.Equal(2, Assert.Single(sql.Parameters).Value);
    }

    [Fact]
    public void Formatted_date_strings_are_not_evaluated_on_the_client()
    {
        using var db = new TestDbContext();
        Assert.Throws<Expressions.UnsupportedQueryExpressionException>(() =>
            db.DateOnlyTimeOnlyRows.Select(x => x.RequiredDate.ToString("yyyy")).ToSql());
    }

    [Fact]
    public void DateOnly_members_and_arithmetic_are_translated()
    {
        using var db = new TestDbContext();
        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.RequiredDate.AddDays(1) == new DateOnly(2024, 3, 1)
                && row.RequiredDate.Year == 2024
                && row.RequiredDate.Month == 2
                && row.RequiredDate.Day == 29
                && row.RequiredDate.DayOfYear == 60
                && row.RequiredDate.DayNumber > 0)
            .ToQuerySql();

        Assert.Contains("(e.\"required_date\" + $1) = make_date($2, $3, $4)", sql.CommandText);
        Assert.Contains("extract(doy from e.\"required_date\")::int = $8", sql.CommandText);
        Assert.Equal([1, 2024, 3, 1, 2024, 2, 29, 60, 0], sql.Parameters.Select(p => p.Value).ToArray());
    }

    [Fact]
    public void DateOnly_and_TimeOnly_values_are_parameterized_in_where_order()
    {
        using var db = new TestDbContext();
        var date = new DateOnly(2026, 2, 3);
        var time = new TimeOnly(14, 25, 36, 123);

        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.RequiredDate == date && row.RequiredTime >= time)
            .ToQuerySql();

        Assert.Equal(
            "SELECT e.\"id\", e.\"required_date\", e.\"optional_date\", e.\"required_time\", e.\"optional_time\" FROM \"date_only_time_only_rows\" AS e WHERE ((e.\"required_date\" = $1) AND (e.\"required_time\" >= $2))",
            sql.CommandText);
        Assert.Equal([date, time], sql.Parameters.Select(parameter => parameter.Value).ToArray());
    }

    [Fact]
    public void Nullable_DateOnly_and_TimeOnly_null_comparisons_use_is_null()
    {
        using var db = new TestDbContext();

        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.OptionalDate == null && row.OptionalTime != null)
            .ToQuerySql();

        Assert.Contains("e.\"optional_date\" IS NULL", sql.CommandText);
        Assert.Contains("e.\"optional_time\" IS NOT NULL", sql.CommandText);
        Assert.Empty(sql.Parameters);
    }

    [Fact]
    public void Insert_includes_date_and_time_values_and_nullable_nulls()
    {
        using var db = new TestDbContext();
        var row = new DateOnlyTimeOnlyRow
        {
            RequiredDate = new DateOnly(2026, 2, 3),
            OptionalDate = null,
            RequiredTime = new TimeOnly(14, 25, 36),
            OptionalTime = null
        };

        var sql = db.DateOnlyTimeOnlyRows.ToInsertSql(row);

        Assert.Equal(
            "INSERT INTO \"date_only_time_only_rows\" (\"required_date\", \"optional_date\", \"required_time\", \"optional_time\") VALUES ($1, $2, $3, $4) RETURNING \"id\", \"required_date\", \"optional_date\", \"required_time\", \"optional_time\"",
            sql.CommandText);
        Assert.Equal(
            [row.RequiredDate, null, row.RequiredTime, null],
            sql.Parameters.Select(parameter => parameter.Value).ToArray());
    }

    [Fact]
    public void Update_can_assign_nullable_date_and_time_values()
    {
        using var db = new TestDbContext();
        var date = new DateOnly(2026, 3, 4);
        var time = new TimeOnly(8, 9, 10);

        var sql = db.DateOnlyTimeOnlyRows
            .Where(row => row.Id == 7)
            .ToUpdateSql(setters => setters
                .Set(row => row.OptionalDate, date)
                .Set(row => row.OptionalTime, time));

        Assert.Equal(
            "UPDATE \"date_only_time_only_rows\" AS e SET \"optional_date\" = $1, \"optional_time\" = $2 WHERE (e.\"id\" = $3)",
            sql.CommandText);
        Assert.Equal([date, time, 7], sql.Parameters.Select(parameter => parameter.Value).ToArray());
    }
}
