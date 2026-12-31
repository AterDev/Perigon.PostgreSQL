using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Npgsql;
using Perigon.PostgreSQL.Metadata;

namespace Perigon.PostgreSQL.NativeAotSmoke;

public sealed class SmokeProduct
{
    public Guid OwnedClientId { get; set; }
    public int Number { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; }
}

public sealed class SmokeTag
{
    public Guid Id { get; set; }
}

public sealed class SmokeProductTag
{
    public Guid ClientId { get; set; }
    public int ProductNumber { get; set; }
    public Guid TagId { get; set; }
    public SmokeProduct? Product { get; set; }
    public SmokeTag? Tag { get; set; }
}

public sealed class SmokeProductNote
{
    public Guid Id { get; set; }
    public int ProductNumber { get; set; }
    public Guid ClientId { get; set; }
    public SmokeProduct? Product { get; set; }
}

public sealed class SmokeCompositeContext : DbContext
{
    public SmokeCompositeContext() : base(_ => { }) { }
    public SmokeCompositeContext(string connectionString) : base(options => options.UsePostgres(connectionString)) { }

    public DbSet<SmokeProduct> Products => Set<SmokeProduct>();
    public DbSet<SmokeTag> Tags => Set<SmokeTag>();
    public DbSet<SmokeProductTag> ProductTags => Set<SmokeProductTag>();
    public DbSet<SmokeProductNote> Notes => Set<SmokeProductNote>();

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The compiler emits Expression.New for the anonymous selectors. The mapping reads their arguments only. VerifyMetadata checks each member in the published executable.")]
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<SmokeProduct>();
        entity.ToTable("smoke_products");
        entity.HasKey(e => new { e.OwnedClientId, e.Number });
        entity.HasIndex(e => new { e.OwnedClientId, e.Code }).IsUnique().HasDatabaseName("ux_smoke_client_code");
        entity.HasIndex(e => new { e.Code, e.OwnedClientId })
            .HasDatabaseName("ix_smoke_active_products")
            .IncludeProperties(e => new { e.Name, e.Number })
            .HasFilter("\"active\" = true");

        modelBuilder.Entity<SmokeProductNote>().HasOne(n => n.Product).WithMany()
            .HasForeignKey(n => new { n.ClientId, n.ProductNumber })
            .HasConstraintName("fk_smoke_note_product");

        entity.HasMany<SmokeTag>().WithMany()
            .UsingEntity<SmokeProductTag>(link => link.Product, link => link.Tag,
                link => new { link.ClientId, link.ProductNumber }, link => link.TagId)
            .HasKey(link => new { link.ClientId, link.ProductNumber, link.TagId });
    }
}

public sealed class SmokeProductGroup
{
    public Guid Client { get; set; }
    public bool Active { get; set; }
    public int Count { get; set; }
}

internal static class CompositeMappingSmoke
{
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The composite conflict target reads only Expression.New arguments. The smoke verifies both SQL and execution.")]
    private static Expression<Func<SmokeProduct, object>> ConflictKey() => e => new { e.OwnedClientId, e.Code };

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The group key is read as an expression tree. The published smoke materializes the generated SmokeProductGroup projection.")]
    private static IQueryable<SmokeProductGroup> Groups(SmokeCompositeContext db) =>
        db.Products.GroupBy(p => new { p.OwnedClientId, p.Active })
            .Select(g => new SmokeProductGroup { Client = g.Key.OwnedClientId, Active = g.Key.Active, Count = g.Count() });

    public static void VerifyMetadata()
    {
        using var db = new SmokeCompositeContext();
        var product = db.Products.Model;
        var link = db.ProductTags.Model;
        if (!product.IsGenerated || !link.IsGenerated || !db.Notes.Model.IsGenerated || !db.Tags.Model.IsGenerated)
            throw new InvalidOperationException("Composite mappings require source-generated metadata.");

        CheckColumns(product.PrimaryKeys, "owned_client_id", "number");
        var unique = product.Indexes.Single(i => i.IndexName == "ux_smoke_client_code");
        var covering = product.Indexes.Single(i => i.IndexName == "ix_smoke_active_products");
        if (!unique.IsUnique || covering.IsUnique || covering.Filter != "\"active\" = true")
            throw new InvalidOperationException("Unexpected unique or partial index configuration.");
        CheckColumns(unique.Columns, "owned_client_id", "code");
        CheckColumns(covering.Columns, "code", "owned_client_id");
        CheckColumns(covering.IncludeColumns, "name", "number");

        CheckColumns(link.PrimaryKeys, "client_id", "product_number", "tag_id");
        CheckColumns(link.ForeignKeys.Single(f => f.PrincipalEntity.ClrType == typeof(SmokeTag)).DependentColumns, "tag_id");
        foreach (var model in new[] { db.Notes.Model, link })
        {
            var fk = model.ForeignKeys.Single(f => f.PrincipalEntity.ClrType == typeof(SmokeProduct));
            CheckColumns(fk.DependentColumns, "client_id", "product_number");
            CheckColumns(fk.PrincipalColumns, "owned_client_id", "number");
        }
        var table = db.GetMigrationModel().Tables.Single(t => t.Name == product.TableName);
        if (table.PrimaryKey is null || !table.PrimaryKey.Columns.SequenceEqual(["owned_client_id", "number"]) ||
            !table.Indexes.Single(i => i.Name == covering.IndexName).IncludeColumns.SequenceEqual(["name", "number"]))
            throw new InvalidOperationException("Composite migration metadata lost columns or their order.");

        var upsert = db.Products.ToUpsertSql([new SmokeProduct()], ConflictKey());
        if (!upsert.CommandText.Contains("ON CONFLICT (\"owned_client_id\", \"code\") DO UPDATE", StringComparison.Ordinal) ||
            !Groups(db).ToSql().CommandText.Contains("GROUP BY e.\"owned_client_id\", e.\"active\"", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected composite conflict or grouping SQL.");
        Console.WriteLine("NativeAOT composite mapping metadata and SQL passed.");
    }

    private static void CheckColumns(IReadOnlyList<ColumnModel> columns, params string[] expected)
    {
        var actual = columns.Select(c => c.ColumnName).ToArray();
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
    }

    public static async Task VerifyDatabaseAsync(string connectionString)
    {
        await using var db = new SmokeCompositeContext(connectionString);
        await db.EnsureCreatedAsync();
        await using (var command = db.GetDataSource().CreateCommand("""
            SELECT pg_get_indexdef(indexrelid)
            FROM pg_index
            WHERE indexrelid = 'ix_smoke_active_products'::regclass
            """))
        {
            if (await command.ExecuteScalarAsync() is not string definition ||
                !definition.Contains("(code, owned_client_id) INCLUDE (name, number) WHERE", StringComparison.Ordinal))
                throw new InvalidOperationException("Missing filtered composite covering index.");
        }

        var client = Guid.NewGuid();
        var other = Guid.NewGuid();
        Task<SmokeProduct> Insert(Guid owner, int number, string code) =>
            db.Products.InsertAsync(new SmokeProduct { OwnedClientId = owner, Number = number, Code = code, Active = true });

        var first = await Insert(client, 1, "A");
        await Insert(other, 1, "A");
        await Insert(client, 2, "B");
        await ExpectViolationAsync(() => Insert(client, 1, "C"), PostgresErrorCodes.UniqueViolation, "pk_smoke_products");
        await ExpectViolationAsync(() => Insert(client, 3, "A"), PostgresErrorCodes.UniqueViolation, "ux_smoke_client_code");

        first.Name = "updated";
        var affected = await db.Products.UpsertManyAsync([first], ConflictKey());
        var updated = await db.Products.Where(p => p.Name == "updated" && p.OwnedClientId == client).ToListAsync();
        var groups = await Groups(db).ToListAsync();
        if (affected != 1 || updated.Single().Number != 1 ||
            groups.Single(g => g.Client == client && g.Active).Count != 2 ||
            groups.Single(g => g.Client == other && g.Active).Count != 1)
            throw new InvalidOperationException("Composite conflict handling or grouping crossed client boundaries.");

        await db.Notes.InsertAsync(new SmokeProductNote { ClientId = client, ProductNumber = 2 });
        await ExpectViolationAsync(() => db.Notes.InsertAsync(new SmokeProductNote { ClientId = other, ProductNumber = 2 }),
            PostgresErrorCodes.ForeignKeyViolation, "fk_smoke_note_product");

        var tag = await db.Tags.InsertAsync(new SmokeTag { Id = Guid.NewGuid() });
        var link = new SmokeProductTag { ClientId = client, ProductNumber = 1, TagId = tag.Id };
        await db.ProductTags.InsertAsync(link);
        await ExpectViolationAsync(() => db.ProductTags.InsertAsync(link), PostgresErrorCodes.UniqueViolation,
            "pk_" + db.ProductTags.Model.TableName);
        Console.WriteLine("NativeAOT PostgreSQL composite keys, indexes and relationships passed.");
    }

    private static async Task ExpectViolationAsync(Func<Task> insert, string state, string constraint)
    {
        try { await insert(); }
        catch (PostgresException error) when (error.SqlState == state && error.ConstraintName == constraint) { return; }
        throw new InvalidOperationException($"Expected PostgreSQL error {state} for {constraint}.");
    }
}
