namespace Perigon.PostgreSQL.IntegrationTests;

public sealed class ListContainsResource
{
    public Guid Id { get; set; }
    public Guid CategoryId { get; set; }
    public Guid? GroupId { get; set; }
    public DateTimeOffset UpdatedTime { get; set; }
}

public sealed class ResourceGroupCount
{
    public Guid? GroupId { get; set; }
    public long Count { get; set; }
}

public sealed class ListContainsContext(string connectionString) : DbContext(b => b.UsePostgres(connectionString))
{
    public DbSet<ListContainsResource> Resources => Set<ListContainsResource>();
}

[Collection(PostgresCollection.Name)]
public sealed class ListContainsIntegrationTests(DockerPostgresFixture fixture)
{
    [Fact]
    public async Task Thousand_ids_filter_updates_and_projections_with_one_array_parameter()
    {
        await using var db = new ListContainsContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();
        var categoryId = Guid.NewGuid();
        var rows = Enumerable.Range(0, 1001).Select(_ => new ListContainsResource
        {
            Id = Guid.NewGuid(),
            CategoryId = categoryId,
            UpdatedTime = DateTimeOffset.UnixEpoch
        }).ToArray();
        await db.Resources.BulkInsertAsync(rows);
        var ids = rows.Take(1000).Select(r => r.Id).ToList();
        var groupId = Guid.NewGuid();
        var resources = db.Resources.Where(r => r.CategoryId == categoryId);

        var updated = await resources.Where(r => ids.Contains(r.Id))
            .ExecuteUpdateAsync(s => s.Set(r => r.GroupId, groupId));
        Assert.Equal(1000, updated);

        var projected = await resources.Select(r => r.Id)
            .Where(id => ids.Contains(id)).ToScalarListAsync();
        Assert.True(ids.ToHashSet().SetEquals(projected));

        List<long> counts = [1000];
        var groups = await resources.GroupBy(r => r.GroupId)
            .Select(g => new ResourceGroupCount { GroupId = g.Key, Count = g.LongCount() })
            .Where(g => counts.Contains(g.Count))
            .ToListAsync();
        var group = Assert.Single(groups);
        Assert.Equal(groupId, group.GroupId);
        Assert.Equal(1000, group.Count);

        long[] excludedCounts = [1000];
        var remaining = await resources.GroupBy(r => r.GroupId)
            .Select(g => new ResourceGroupCount { GroupId = g.Key, Count = g.LongCount() })
            .Where(g => !excludedCounts.Contains(g.Count))
            .OrderBy(g => g.Count)
            .ToListAsync();
        Assert.Equal(1, Assert.Single(remaining).Count);

        Assert.Equal(1000, await resources.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync());
        Assert.Equal(rows[^1].Id, Assert.Single(await resources.ToListAsync()).Id);
    }

    [Fact]
    public async Task List_contains_updates_only_matching_resources()
    {
        await using var db = new ListContainsContext(fixture.ConnectionString);
        await db.EnsureCreatedAsync();
        var rows = await db.Resources.InsertManyReturningAsync(
        [
            new ListContainsResource { UpdatedTime = DateTimeOffset.UnixEpoch },
            new ListContainsResource { UpdatedTime = DateTimeOffset.UnixEpoch },
            new ListContainsResource { UpdatedTime = DateTimeOffset.UnixEpoch }
        ]);
        List<Guid> ids = [rows[0].Id, rows[1].Id];
        var input = new { CategoryId = Guid.NewGuid() };
        Guid? groupId = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow.AddMilliseconds(-1);

        var count = await db.Resources.Where(resource => ids.Contains(resource.Id))
            .ExecuteUpdateAsync(setter => setter
                .Set(resource => resource.CategoryId, input.CategoryId)
                .Set(resource => resource.GroupId, groupId)
                .Set(resource => resource.UpdatedTime, DateTimeOffset.UtcNow));

        Assert.Equal(2, count);
        var matched = await db.Resources.Where(r => ids.Contains(r.Id)).ToListAsync();
        Assert.Equal(2, matched.Count);
        Assert.All(matched, r =>
        {
            Assert.Equal(input.CategoryId, r.CategoryId);
            Assert.Equal(groupId, r.GroupId);
            Assert.InRange(r.UpdatedTime, before, DateTimeOffset.UtcNow);
        });
        var otherId = rows[2].Id;
        var other = await db.Resources.Where(r => r.Id == otherId).FirstOrDefaultAsync();
        Assert.NotNull(other);
        Assert.Equal(Guid.Empty, other.CategoryId);
        Assert.Null(other.GroupId);
        Assert.Equal(DateTimeOffset.UnixEpoch, other.UpdatedTime);

        ids.Clear();
        Assert.Equal(0, await db.Resources.Where(r => ids.Contains(r.Id))
            .ExecuteUpdateAsync(s => s.Set(r => r.CategoryId, Guid.Empty)));
    }
}
