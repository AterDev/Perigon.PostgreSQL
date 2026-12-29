namespace Perigon.PostgreSQL.IntegrationTests;

[Collection(PostgresCollection.Name)]
public sealed class TimeOnlyMethodsIntegrationTests(DockerPostgresFixture fixture)
{
    [Fact]
    public async Task TimeOnly_members_arithmetic_and_conversions_round_trip_at_full_precision()
    {
        await using var db = new DateOnlyTimeOnlyStorageContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();

        var id = Guid.NewGuid();
        var marker = $"time-methods-{id:N}";
        var value = new TimeOnly(23, 59, 58, 987, 654);
        var add = new TimeSpan(0, 0, 2, 3, 4);
        var timeSpan = value.ToTimeSpan();
        try
        {
            await db.Rows.InsertAsync(new DateOnlyTimeOnlyStorageRow
            {
                Id = id,
                RequiredDate = new DateOnly(2024, 2, 29),
                RequiredTime = value,
                OptionalTime = value,
                Timestamp = new DateTime(2024, 2, 29, 23, 59, 58, 987, DateTimeKind.Utc).AddTicks(6540),
                Name = marker
            });

            var result = Assert.Single(await db.Rows.Where(x => x.Id == id).Select(x => new TimeOnlyParts
            {
                Hour = x.RequiredTime.Hour,
                Minute = x.RequiredTime.Minute,
                Second = x.RequiredTime.Second,
                Millisecond = x.RequiredTime.Millisecond,
                Microsecond = x.RequiredTime.Microsecond,
                Nanosecond = x.RequiredTime.Nanosecond,
                AddHours = x.RequiredTime.AddHours(1),
                AddMinutes = x.RequiredTime.AddMinutes(2),
                AddTimeSpan = x.RequiredTime.Add(add),
                FromDateTimeUtc = TimeOnly.FromDateTime(x.Timestamp),
                FromTimeSpan = TimeOnly.FromTimeSpan(timeSpan),
                ToTimeSpan = x.RequiredTime.ToTimeSpan(),
                Difference = x.RequiredTime - value,
                NullableHour = x.OptionalTime!.Value.Hour
            }).ToListAsync());

            Assert.Equal(23, result.Hour);
            Assert.Equal(59, result.Minute);
            Assert.Equal(58, result.Second);
            Assert.Equal(987, result.Millisecond);
            Assert.Equal(654, result.Microsecond);
            Assert.Equal(0, result.Nanosecond);
            Assert.Equal(value.AddHours(1), result.AddHours);
            Assert.Equal(value.AddMinutes(2), result.AddMinutes);
            Assert.Equal(value.Add(add), result.AddTimeSpan);
            Assert.Equal(value, result.FromDateTimeUtc);
            Assert.Equal(value, result.FromTimeSpan);
            Assert.Equal(timeSpan, result.ToTimeSpan);
            Assert.Equal(TimeSpan.Zero, result.Difference);
            Assert.Equal(23, result.NullableHour);

            var query = db.Rows.Where(x => x.Id == id);
            Assert.Equal(value.Ticks, Assert.Single(await query.Select(x => x.RequiredTime.Ticks).ToScalarListAsync()));
            var hours = 0.5;
            Assert.Equal(value.AddHours(-hours), Assert.Single(await query.Select(x => x.RequiredTime.AddHours(-hours)).ToScalarListAsync()));
            Assert.Equal(value.AddMinutes(1.5), Assert.Single(await query
                .Select(x => x.RequiredTime.Add(TimeSpan.FromSeconds(90))).ToScalarListAsync()));
            Assert.Equal(value, Assert.Single(await query.Select(x => new TimeOnly(23, 59, 58, 987, 654)).ToScalarListAsync()));
            Assert.Equal(value, Assert.Single(await query.Select(x => new TimeOnly(x.RequiredTime.Ticks)).ToScalarListAsync()));
            Assert.Equal(value, Assert.Single(await query.Select(x => TimeOnly.FromTimeSpan(x.RequiredTime.ToTimeSpan())).ToScalarListAsync()));
            Assert.Equal("23:59:58.987654", Assert.Single(await query.Select(x => x.RequiredTime.ToString()).ToScalarListAsync()));
            Assert.Single(await query.Where(x => x.OptionalTime.HasValue && x.OptionalTime.Value.Equals(value)
                && x.RequiredTime.CompareTo(TimeOnly.MinValue) > 0).ToListAsync());
        }
        finally
        {
            await db.Rows.Where(x => x.Name == marker).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task TimeOnly_is_between_handles_normal_and_cross_midnight_ranges_and_nulls()
    {
        await using var db = new DateOnlyTimeOnlyStorageContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();

        var marker = $"time-between-{Guid.NewGuid():N}";
        var rows = new[]
        {
            NewRow(marker, new TimeOnly(1, 0)),
            NewRow(marker, new TimeOnly(12, 0)),
            NewRow(marker, new TimeOnly(23, 0)),
            new DateOnlyTimeOnlyStorageRow
            {
                Id = Guid.NewGuid(),
                RequiredDate = new DateOnly(2024, 2, 29),
                RequiredTime = new TimeOnly(8, 0),
                OptionalTime = null,
                Name = marker
            }
        };
        try
        {
            await db.Rows.BulkInsertAsync(rows);
            var start = new TimeOnly(23, 0);
            var end = new TimeOnly(2, 0);
            var crossMidnight = await db.Rows
                .Where(x => x.Name == marker && x.RequiredTime.IsBetween(start, end))
                .OrderBy(x => x.RequiredTime)
                .Select(x => x.RequiredTime)
                .ToScalarListAsync();
            Assert.Equal([new TimeOnly(1, 0), new TimeOnly(23, 0)], crossMidnight);
            var early = db.Rows.Where(x => x.Name == marker && x.RequiredTime == new TimeOnly(1, 0));
            Assert.Equal(TimeSpan.FromHours(2), Assert.Single(await early.Select(x => x.RequiredTime - start).ToScalarListAsync()));
            Assert.Equal(new TimeOnly(23, 30), Assert.Single(await early.Select(x => x.RequiredTime.AddMinutes(-90)).ToScalarListAsync()));
            var grouped = await db.Rows.Where(x => x.Name == marker)
                .GroupBy(x => x.RequiredTime.AddHours(1).Hour)
                .Select(g => new HourGroup { Hour = g.Key, Count = g.Count() }).ToListAsync();
            Assert.Equal([0, 2, 9, 13], grouped.Select(g => g.Hour).Order().ToArray());
            Assert.All(grouped, g => Assert.Equal(1, g.Count));

            var regular = await db.Rows
                .Where(x => x.Name == marker && x.RequiredTime.IsBetween(new TimeOnly(1, 0), new TimeOnly(12, 0)))
                .OrderBy(x => x.RequiredTime)
                .Select(x => x.RequiredTime)
                .ToScalarListAsync();
            Assert.Equal([new TimeOnly(1, 0), new TimeOnly(8, 0)], regular);
            Assert.Empty(await db.Rows.Where(x => x.Name == marker && x.RequiredTime.IsBetween(start, start)).ToListAsync());
            var query = db.Rows.Where(x => x.Name == marker && x.OptionalTime == null);
            Assert.Null(Assert.Single(await query.Select(x => (int?)x.OptionalTime!.Value.Nanosecond).ToScalarListAsync()));
            Assert.Null(Assert.Single(await query.Select(x => (TimeOnly?)x.OptionalTime!.Value.AddMinutes(5)).ToScalarListAsync()));
            Assert.Null(Assert.Single(await query.Select(x => x.OptionalTime - start).ToScalarListAsync()));

            var nulls = await db.Rows.Where(x => x.Name == marker && x.OptionalTime == null).ToListAsync();
            Assert.Single(nulls);
        }
        finally
        {
            await db.Rows.Where(x => x.Name == marker).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task TimeOnly_from_datetime_preserves_utc_and_timestamp_without_time_zone_calendar_values()
    {
        await using var db = new DateOnlyTimeOnlyStorageContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();
        var id = Guid.NewGuid();
        var marker = $"time-from-date-{id:N}";
        try
        {
            await db.Rows.InsertAsync(new DateOnlyTimeOnlyStorageRow
            {
                Id = id,
                RequiredDate = new DateOnly(2024, 2, 29),
                RequiredTime = new TimeOnly(4, 5, 6),
                Timestamp = new DateTime(2024, 2, 29, 4, 5, 6, DateTimeKind.Utc),
                LocalTimestamp = new DateTime(2024, 2, 29, 4, 5, 6),
                Name = marker
            });

            var query = db.Rows.Where(x => x.Id == id);
            Assert.Equal(new TimeOnly(4, 5, 6), Assert.Single(await query.Select(x => TimeOnly.FromDateTime(x.Timestamp)).ToScalarListAsync()));
            Assert.Equal(new TimeOnly(4, 5, 6), Assert.Single(await query.Select(x => TimeOnly.FromDateTime(x.LocalTimestamp)).ToScalarListAsync()));
            Assert.Equal(TimeSpan.Zero, Assert.Single(await query.Select(x => x.RequiredTime - new TimeOnly(4, 5, 6)).ToScalarListAsync()));
        }
        finally
        {
            await db.Rows.Where(x => x.Name == marker).ExecuteDeleteAsync();
        }
    }

    private static DateOnlyTimeOnlyStorageRow NewRow(string marker, TimeOnly time) => new()
    {
        Id = Guid.NewGuid(),
        RequiredDate = new DateOnly(2024, 2, 29),
        RequiredTime = time,
        OptionalTime = time,
        Name = marker
    };

    private sealed class HourGroup
    {
        public int Hour { get; set; }
        public int Count { get; set; }
    }

    private sealed class TimeOnlyParts
    {
        public int Hour { get; set; }
        public int Minute { get; set; }
        public int Second { get; set; }
        public int Millisecond { get; set; }
        public int Microsecond { get; set; }
        public int Nanosecond { get; set; }
        public TimeOnly AddHours { get; set; }
        public TimeOnly AddMinutes { get; set; }
        public TimeOnly AddTimeSpan { get; set; }
        public TimeOnly FromDateTimeUtc { get; set; }
        public TimeOnly FromTimeSpan { get; set; }
        public TimeSpan ToTimeSpan { get; set; }
        public TimeSpan Difference { get; set; }
        public int NullableHour { get; set; }
    }
}
