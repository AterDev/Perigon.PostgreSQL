namespace Perigon.PostgreSQL.Tests.Models;

public sealed class DateOnlyTimeOnlyRow
{
    public int Id { get; set; }

    public DateOnly RequiredDate { get; set; }

    public DateOnly? OptionalDate { get; set; }

    public TimeOnly RequiredTime { get; set; }

    public TimeOnly? OptionalTime { get; set; }
}
