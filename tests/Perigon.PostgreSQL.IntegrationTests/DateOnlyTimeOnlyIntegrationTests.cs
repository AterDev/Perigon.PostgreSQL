using System.ComponentModel.DataAnnotations.Schema;
using Perigon.PostgreSQL.Metadata;

namespace Perigon.PostgreSQL.IntegrationTests;

[Table("date_time_storage_rows")]
public sealed class DateOnlyTimeOnlyStorageRow
{
    public Guid Id { get; set; }

    public DateOnly RequiredDate { get; set; }

    public DateOnly? OptionalDate { get; set; }

    public TimeOnly RequiredTime { get; set; }

    public TimeOnly? OptionalTime { get; set; }

    public DateOnly[]? DateValues { get; set; }

    public TimeOnly[]? TimeValues { get; set; }

    public DateTime Timestamp { get; set; }

    [Column(TypeName = "timestamp without time zone")]
    public DateTime LocalTimestamp { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed class DateOnlyTimeOnlyStorageContext(string connectionString)
    : DbContext(builder => builder.UsePostgres(connectionString))
{
    public DbSet<DateOnlyTimeOnlyStorageRow> Rows => Set<DateOnlyTimeOnlyStorageRow>();
}

[Collection(PostgresCollection.Name)]
public sealed class DateOnlyTimeOnlyIntegrationTests(DockerPostgresFixture fixture)
{
    [Fact]
    public async Task DateOnly_members_constructors_and_arithmetic_translate_and_round_trip()
    {
        await using var db = new DateOnlyTimeOnlyStorageContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();
        var id = Guid.NewGuid();
        var day = new DateOnly(2024, 2, 29);
        await db.Rows.InsertAsync(new DateOnlyTimeOnlyStorageRow
        {
            Id = id,
            RequiredDate = day,
            OptionalDate = day,
            RequiredTime = new TimeOnly(1, 2),
            Timestamp = new DateTime(2024, 2, 29, 18, 30, 0, DateTimeKind.Utc),
            LocalTimestamp = new DateTime(2024, 2, 29, 0, 30, 0),
            Name = "date-only-methods"
        });

        var result = Assert.Single(await db.Rows.Where(x => x.Id == id).Select(x => new DateParts
        {
            AddDays = x.RequiredDate.AddDays(1),
            AddMonths = x.RequiredDate.AddMonths(1),
            AddYears = x.RequiredDate.AddYears(1),
            Year = x.RequiredDate.Year,
            Month = x.RequiredDate.Month,
            Day = x.RequiredDate.Day,
            DayOfWeek = x.RequiredDate.DayOfWeek,
            DayOfYear = x.RequiredDate.DayOfYear,
            DayNumber = x.RequiredDate.DayNumber,
            FromDateTime = DateOnly.FromDateTime(x.Timestamp),
            FromDayNumber = DateOnly.FromDayNumber(x.RequiredDate.DayNumber),
            ToDateTime = x.RequiredDate.ToDateTime(TimeOnly.MinValue),
            Difference = x.RequiredDate.DayNumber - x.OptionalDate!.Value.AddDays(-1).DayNumber,
            NullableYear = x.OptionalDate!.Value.Year
        }).ToListAsync());

        Assert.Equal(new DateOnly(2024, 3, 1), result.AddDays);
        Assert.Equal(new DateOnly(2024, 3, 29), result.AddMonths);
        Assert.Equal(new DateOnly(2025, 2, 28), result.AddYears);
        Assert.Equal(2024, result.Year);
        Assert.Equal(2, result.Month);
        Assert.Equal(29, result.Day);
        Assert.Equal(DayOfWeek.Thursday, result.DayOfWeek);
        Assert.Equal(60, result.DayOfYear);
        Assert.Equal(day.DayNumber, result.DayNumber);
        Assert.Equal(day, result.FromDateTime);
        Assert.Equal(day, result.FromDayNumber);
        Assert.Equal(day.ToDateTime(TimeOnly.MinValue), result.ToDateTime);
        Assert.Equal(1, result.Difference);
        Assert.Equal(2024, result.NullableYear);

        var query = db.Rows.Where(x => x.Id == id);
        var monthEnd = new DateOnly(2024, 1, 31);
        Assert.Equal(day, Assert.Single(await query.Select(x => monthEnd.AddMonths(1)).ToScalarListAsync()));
        Assert.Equal(day.ToDateTime(new TimeOnly(9, 30)), Assert.Single(await query
            .Select(x => x.RequiredDate.ToDateTime(new TimeOnly(9, 30))).ToScalarListAsync()));
        Assert.Equal(day, Assert.Single(await query.Select(x => DateOnly.FromDateTime(x.LocalTimestamp)).ToScalarListAsync()));
        Assert.Equal(29, Assert.Single(await query.Select(x => x.LocalTimestamp.Day).ToScalarListAsync()));
        Assert.Equal(29, Assert.Single(await query.Select(x => x.Timestamp.Day).ToScalarListAsync()));
        Assert.Equal("2024-02-29", Assert.Single(await query.Select(x => x.RequiredDate.ToString()).ToScalarListAsync()));
        Assert.Single(await query.Where(x => x.RequiredDate.Equals(day) && x.RequiredDate.CompareTo(day) == 0
            && x.RequiredDate.AddDays(1) == new DateOnly(2024, 3, 1)).ToListAsync());
        var group = Assert.Single(await query.GroupBy(x => x.RequiredDate.AddDays(2))
            .Select(g => new DateGroup { Date = g.Key, Count = g.Count() }).ToListAsync());
        Assert.Equal(day.AddDays(2), group.Date);
        Assert.Equal(1, group.Count);
    }

    [Fact]
    public async Task Copy_preserves_midnight_empty_arrays_and_nullable_scalar_values()
    {
        await using var db = new DateOnlyTimeOnlyStorageContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();
        var day = new DateOnly(2000, 1, 1);
        var id = Guid.NewGuid();
        await db.Rows.BulkInsertAsync([new DateOnlyTimeOnlyStorageRow
        {
            Id = id,
            RequiredDate = day,
            RequiredTime = TimeOnly.MinValue,
            OptionalTime = TimeOnly.MinValue,
            DateValues = [],
            TimeValues = [TimeOnly.MinValue, new TimeOnly(12, 0)]
        }]);

        var query = db.Rows.Where(row => row.Id == id);
        var row = Assert.Single(await query.ToListAsync());
        Assert.Equal(day, row.RequiredDate);
        Assert.Equal(TimeOnly.MinValue, row.RequiredTime);
        Assert.Empty(Assert.IsType<DateOnly[]>(row.DateValues));
        Assert.Equal([TimeOnly.MinValue, new TimeOnly(12, 0)], Assert.IsType<TimeOnly[]>(row.TimeValues));
        Assert.Null(Assert.Single(await query.Select(x => x.OptionalDate).ToScalarListAsync()));
        Assert.Null(Assert.Single(await query.Select(x => (DateOnly?)x.OptionalDate!.Value.AddMonths(1)).ToScalarListAsync()));
        Assert.Equal(TimeOnly.MinValue, Assert.Single(await query.Select(x => x.OptionalTime).ToScalarListAsync()));
    }

    [Fact]
    public async Task DateOnly_and_TimeOnly_properties_create_round_trip_query_update_and_delete()
    {
        await using var db = new DateOnlyTimeOnlyStorageContext(fixture.ConnectionString);
        Assert.True(EntityModel.For<DateOnlyTimeOnlyStorageRow>().IsGenerated);
        await db.EnsureCreatedAsync();

        Assert.Equal("date", await ReadUserDefinedTypeAsync(db, "required_date"));
        Assert.Equal("date", await ReadUserDefinedTypeAsync(db, "optional_date"));
        Assert.Equal("time", await ReadUserDefinedTypeAsync(db, "required_time"));
        Assert.Equal("time", await ReadUserDefinedTypeAsync(db, "optional_time"));
        Assert.Equal("_date", await ReadUserDefinedTypeAsync(db, "date_values"));
        Assert.Equal("_time", await ReadUserDefinedTypeAsync(db, "time_values"));

        var expectedDate = new DateOnly(2024, 2, 29);
        var nextDate = expectedDate.AddDays(1);
        var expectedTime = new TimeOnly(23, 59, 59, 999, 999);
        var first = await db.Rows.InsertAsync(new DateOnlyTimeOnlyStorageRow
        {
            Id = Guid.NewGuid(),
            RequiredDate = expectedDate,
            OptionalDate = nextDate,
            RequiredTime = expectedTime,
            OptionalTime = expectedTime.Add(TimeSpan.FromMinutes(1)),
            DateValues = [expectedDate, nextDate],
            TimeValues = [expectedTime, expectedTime.Add(TimeSpan.FromMinutes(1))],
            Name = "with-values"
        });
        var second = new DateOnlyTimeOnlyStorageRow
        {
            Id = Guid.NewGuid(),
            RequiredDate = expectedDate.AddDays(2),
            RequiredTime = expectedTime.Add(TimeSpan.FromHours(1)),
            Name = "with-null-values"
        };
        await db.Rows.BulkInsertAsync([second]);

        var matches = await db.Rows
            .Where(row => row.RequiredDate == expectedDate && row.OptionalDate == nextDate
                && row.RequiredTime == expectedTime)
            .ToListAsync();
        var matched = Assert.Single(matches);
        Assert.Equal(first.Id, matched.Id);
        Assert.Equal(expectedDate, matched.RequiredDate);
        Assert.Equal(nextDate, matched.OptionalDate);
        Assert.Equal(expectedTime, matched.RequiredTime);
        Assert.Equal(expectedTime.Add(TimeSpan.FromMinutes(1)), matched.OptionalTime);
        Assert.NotNull(matched.DateValues);
        Assert.NotNull(matched.TimeValues);
        Assert.Equal([expectedDate, nextDate], matched.DateValues!);
        Assert.Equal([expectedTime, expectedTime.Add(TimeSpan.FromMinutes(1))], matched.TimeValues!);

        var nullValues = await db.Rows
            .Where(row => row.OptionalDate == null && row.OptionalTime == null)
            .ToListAsync();
        var nullRow = Assert.Single(nullValues);
        Assert.Equal(second.Id, nullRow.Id);
        Assert.Null(nullRow.OptionalDate);
        Assert.Null(nullRow.OptionalTime);
        Assert.Null(nullRow.DateValues);
        Assert.Null(nullRow.TimeValues);

        var projectedDates = await db.Rows
            .Where(row => row.Id == first.Id)
            .Select(row => row.RequiredDate)
            .ToScalarListAsync();
        Assert.Equal(expectedDate, Assert.Single(projectedDates));

        Assert.Equal(1, await db.Rows
            .Where(row => row.Id == second.Id)
            .ExecuteUpdateAsync(set => set
                .Set(row => row.OptionalDate, expectedDate)
                .Set(row => row.OptionalTime, expectedTime)));

        var updated = Assert.Single(await db.Rows.Where(row => row.Id == second.Id).ToListAsync());
        Assert.Equal(expectedDate, updated.OptionalDate);
        Assert.Equal(expectedTime, updated.OptionalTime);

        Assert.Equal(1, await db.Rows
            .Where(row => row.Id == first.Id)
            .ExecuteUpdateAsync(set => set
                .Set(row => row.OptionalDate, (DateOnly?)null)
                .Set(row => row.OptionalTime, (TimeOnly?)null)));
        var cleared = Assert.Single(await db.Rows.Where(row => row.Id == first.Id).ToListAsync());
        Assert.Null(cleared.OptionalDate);
        Assert.Null(cleared.OptionalTime);

        Assert.Equal(1, await db.Rows.Where(row => row.Id == first.Id).ExecuteDeleteAsync());
        Assert.Empty(await db.Rows.Where(row => row.Id == first.Id).ToListAsync());
    }

    private static async Task<string?> ReadUserDefinedTypeAsync(DateOnlyTimeOnlyStorageContext db, string columnName)
    {
        await using var connection = await db.GetDataSource().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT udt_name
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND table_name = $1
              AND column_name = $2
            """;
        command.Parameters.AddWithValue(db.Rows.Model.TableName);
        command.Parameters.AddWithValue(columnName);
        return (string?)await command.ExecuteScalarAsync();
    }
}
public sealed class DateGroup
{
    public DateOnly Date { get; set; }
    public int Count { get; set; }
}

public sealed class DateParts
{
    public DateOnly AddDays { get; set; }
    public DateOnly AddMonths { get; set; }
    public DateOnly AddYears { get; set; }
    public int Year { get; set; }
    public int Month { get; set; }
    public int Day { get; set; }
    public DayOfWeek DayOfWeek { get; set; }
    public int DayOfYear { get; set; }
    public int DayNumber { get; set; }
    public DateOnly FromDateTime { get; set; }
    public DateOnly FromDayNumber { get; set; }
    public DateTime ToDateTime { get; set; }
    public int NullableYear { get; set; }
    public int Difference { get; set; }
}
