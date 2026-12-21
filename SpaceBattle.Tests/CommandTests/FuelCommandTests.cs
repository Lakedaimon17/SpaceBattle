using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class FuelCommandTests
{
    private sealed class Tank : IFuelCheckable, IFuelBurnable
    {
        public int Fuel { get; set; }
    }

    [Fact]
    public void CheckReadsCurrentBalanceWithoutSpendingIt()
    {
        var tank = new Tank { Fuel = 1 };
        var check = new CheckFuelCommand(tank, 2);
        Assert.ThrowsAny<InvalidOperationException>(check.Execute);
        Assert.Equal(1, tank.Fuel);
        tank.Fuel = 2;
        check.Execute();
        Assert.Equal(2, tank.Fuel);
    }

    [Fact]
    public void BurnRechecksBalanceOnEveryExecution()
    {
        var tank = new Tank { Fuel = 4 };
        var burn = new BurnFuelCommand(tank, 2);
        burn.Execute();
        Assert.Equal(2, tank.Fuel);
        burn.Execute();
        Assert.Equal(0, tank.Fuel);
        Assert.ThrowsAny<InvalidOperationException>(burn.Execute);
        Assert.Equal(0, tank.Fuel);
    }

    [Fact]
    public void NegativeCostCannotCreateFuel()
    {
        var tank = new Tank { Fuel = 1 };
        Assert.Throws<ArgumentOutOfRangeException>(new CheckFuelCommand(tank, -1).Execute);
        Assert.Throws<ArgumentOutOfRangeException>(new BurnFuelCommand(tank, -1).Execute);
        Assert.Equal(1, tank.Fuel);
    }

    [Fact]
    public void EmptyTankAllowsAFreeStep()
    {
        var tank = new Tank();
        new CheckFuelCommand(tank, 0).Execute();
        new BurnFuelCommand(tank, 0).Execute();
        Assert.Equal(0, tank.Fuel);
    }
}
