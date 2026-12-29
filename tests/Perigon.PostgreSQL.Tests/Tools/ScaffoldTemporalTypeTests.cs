using Perigon.PostgreSQL.Tools.CodeGeneration;
using Perigon.PostgreSQL.Tools.ReverseEngineering;

namespace Perigon.PostgreSQL.Tests.Tools;

public sealed class ScaffoldTemporalTypeTests
{
    [Fact]
    public void Generate_maps_date_and_time_columns_to_temporal_clr_types()
    {
        var database = new DatabaseModel(
        [
            new TableModel(
                "public",
                "temporal_values",
                false,
                null,
                [
                    new ColumnModel("required_date", "date", "date", false, false, false, null, null, null, null, null, null),
                    new ColumnModel("optional_date", "date", "date", true, false, false, null, null, null, null, null, null),
                    new ColumnModel("required_time", "time without time zone", "time", false, false, false, null, null, null, null, null, null),
                    new ColumnModel("optional_time", "time without time zone", "time", true, false, false, null, null, null, null, null, null),
                    new ColumnModel("dates", "ARRAY", "_date", false, false, false, null, null, null, null, null, null),
                    new ColumnModel("optional_dates", "ARRAY", "_date", true, false, false, null, null, null, null, null, null),
                    new ColumnModel("times", "ARRAY", "_time", false, false, false, null, null, null, null, null, null),
                    new ColumnModel("optional_times", "ARRAY", "_time", true, false, false, null, null, null, null, null, null)
                ],
                [],
                [],
                [])
        ]);

        var options = new ScaffoldOptions
        {
            ConnectionString = "Host=localhost;Database=demo",
            ContextName = "AppDbContext",
            Namespace = "Demo.Data",
            OutputDirectory = "Generated"
        };

        var files = new ScaffoldCodeGenerator(options).Generate(database);
        var entity = Assert.Single(files, file => file.RelativePath == Path.Combine("Entity", "TemporalValue.cs")).Content;

        Assert.Contains("public DateOnly RequiredDate { get; set; }", entity);
        Assert.Contains("public DateOnly? OptionalDate { get; set; }", entity);
        Assert.Contains("public TimeOnly RequiredTime { get; set; }", entity);
        Assert.Contains("public TimeOnly? OptionalTime { get; set; }", entity);
        Assert.Contains("public DateOnly[] Dates { get; set; } = [];", entity);
        Assert.Contains("public DateOnly[]? OptionalDates { get; set; }", entity);
        Assert.Contains("public TimeOnly[] Times { get; set; } = [];", entity);
        Assert.Contains("public TimeOnly[]? OptionalTimes { get; set; }", entity);
    }
}
