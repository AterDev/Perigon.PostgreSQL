using System.ComponentModel.DataAnnotations.Schema;
using Perigon.PostgreSQL.Metadata;
using Perigon.PostgreSQL.Sql;

namespace Perigon.PostgreSQL.Tests.Metadata;

public sealed class TemporalMappingTests
{
    [Theory]
    [InlineData(nameof(Schedule.Day), "date", false)]
    [InlineData(nameof(Schedule.EndDay), "date", true)]
    [InlineData(nameof(Schedule.Start), "time without time zone", false)]
    [InlineData(nameof(Schedule.End), "time without time zone", true)]
    [InlineData(nameof(Schedule.Days), "date[]", false)]
    [InlineData(nameof(Schedule.Times), "time without time zone[]", true)]
    [InlineData(nameof(Schedule.Override), "time(3)", false)]
    public void Reflection_maps_temporal_columns(string property, string sqlType, bool nullable)
    {
        var model = EntityModel.For<Schedule>();
        Assert.False(model.IsGenerated);
        var column = model.GetColumn(property);
        Assert.Equal(nullable, column.IsNullable);
        Assert.Equal(sqlType, PostgresTypeMapper.Map(column));
    }

    private sealed class Schedule
    {
        public int Id { get; set; }
        [ForeignKey(nameof(Calendar))]
        public DateOnly Day { get; set; }
        public DateOnly? EndDay { get; set; }
        public TimeOnly Start { get; set; }
        [ForeignKey(nameof(Slot))]
        public TimeOnly? End { get; set; }
        public DateOnly[] Days { get; set; } = [];
        public List<TimeOnly>? Times { get; set; }
        [Column(TypeName = "time(3)")]
        public TimeOnly Override { get; set; }
        [NotMapped] public object? Calendar { get; set; }
        [NotMapped] public object? Slot { get; set; }
    }
}
