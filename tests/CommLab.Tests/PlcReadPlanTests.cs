using Backend.Drivers;
using Backend.Drivers.Parsing;
using Backend.Drivers.Planning;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcReadPlanTests
{
    [Fact]
    public void ParserAndPlanKeepOnlyCurrentPollSet()
    {
        var config = PlcRules.Connection(new());
        var parser = new PlcAddressParser();
        var planner = new ReadPackPlanner(parser);
        ReadItemRequest[] old = [new("1", "40001", "Int16")];
        ReadItemRequest[] next = [new("1", "40002", "Int16")];
        Assert.False(planner.BuildPlan(config, old).CacheHit);
        Assert.True(planner.BuildPlan(config, [.. old]).CacheHit);
        Assert.False(planner.BuildPlan(config, next).CacheHit);
        Assert.False(planner.BuildPlan(config, old).CacheHit);
        Assert.True(planner.BuildPlan(config, old).CacheHit);
    }

    [Fact]
    public void LegacyIdentifiersContainingSeparatorsCannotAliasDifferentRequests()
    {
        var planner = new ReadPackPlanner(new());
        var config = PlcRules.Connection(new());
        var real = planner.BuildPlan(config, [new("a", "40001", "Int16"), new("b", "40002", "Int16")]);
        var edited = planner.BuildPlan(config, [new("a|40001|int16|R\nb", "40002", "Int16")]);
        Assert.Equal(2, real.RequestedItemCount);
        Assert.False(edited.CacheHit);
        Assert.Equal(1, edited.RequestedItemCount);
        Assert.Equal(1, Assert.Single(edited.Packs).StartUnit);
    }
}
