using System.ComponentModel.DataAnnotations;
using Perigon.PostgreSQL.Metadata;
using Perigon.PostgreSQL.Sql;

namespace Perigon.PostgreSQL.Tests.Sql;

public sealed class MaxLengthSqlTests
{
    [Fact]
    public void Data_annotations_drive_varchar_length_in_create_table_sql()
    {
        var model = EntityModel.For<LengthAnnotatedUser>();

        Assert.Equal(40, model.GetColumn(nameof(LengthAnnotatedUser.Code)).MaxLength);
        Assert.Equal(320, model.GetColumn(nameof(LengthAnnotatedUser.DisplayName)).MaxLength);

        var sql = CreateTableSqlBuilder.BuildCreateTable(model);

        Assert.Contains("\"code\" character varying(40) NOT NULL", sql);
        Assert.Contains("\"display_name\" character varying(320)", sql);
        Assert.DoesNotContain("\"display_name\" character varying(320) NOT NULL", sql);
    }

    public sealed class LengthAnnotatedUser
    {
        [MaxLength(40)]
        public string Code { get; set; } = "";

        [StringLength(320)]
        public string? DisplayName { get; set; }
    }
}
