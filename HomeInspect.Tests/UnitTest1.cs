using FluentAssertions;
using HomeInspect.Application;
using HomeInspect.Contracts;

namespace HomeInspect.Tests;

public sealed class FindingGrouperTests
{
    [Fact]
    public void Groups_case_insensitively_and_orders_by_severity()
    {
        var input = new[]
        {
            F("plumbing", "Low"),
            F("Electrical", "Critical"),
            F("PLUMBING", "High"),
        };
        var groups = FindingGrouper.Group(input);
        groups.Should().HaveCount(2);
        groups[0].Category.Should().Be("Electrical");
        groups[1].Findings.Should().HaveCount(2);
        groups[1].HighestSeverity.Should().Be("High");
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Info")]
    public void Handles_lowest_severities(string severity)
    {
        FindingGrouper
            .Group(new[] { F("General", severity) })
            .Single()
            .HighestSeverity.Should()
            .Be(severity);
    }

    static FindingResponse F(string category, string severity) =>
        new(Guid.NewGuid(), category, "Tường bị nứt", "title", "description", severity, "Trát vữa", "500k - 2tr VNĐ", .8);
}
