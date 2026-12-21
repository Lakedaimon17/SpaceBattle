using Xunit;
using Moq;
using SpaceBattle.Lib;

public class CreateMacroCommandStrategyTests : ScopedTest
{
    [Fact]
    public void Resolve_Should_Create_And_Execute_MacroCommand()
    {
        new RegisterIoCDependencyMacroCommand().Execute();
        var move = new Mock<ICommand>();
        var log = new Mock<ICommand>();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Move", (Func<object[], object>)(_ => move.Object)).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Log", (Func<object[], object>)(_ => log.Object)).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Specs.Macro.Test", (Func<object[], object>)(_ =>
            new[] { "Move", "Log" }
        )).Execute();

        var strategy = new CreateMacroCommandStrategy("Specs.Macro.Test");

        // Act
        var macro = strategy.Resolve(Array.Empty<object>());

        macro.Execute();

        // Assert
        move.Verify(m => m.Execute(), Times.Once);
        log.Verify(m => m.Execute(), Times.Once);
    }
    [Fact]
    public void Resolve_Should_Throw_When_Spec_Not_Found()
    {
        // Arrange
        var strategy = new CreateMacroCommandStrategy("Specs.Macro.Missing");

        // Act + Assert
        Assert.Throws<ArgumentException>(() =>
        {
            strategy.Resolve(Array.Empty<object>());
        });
    }
    [Fact]
    public void ResolveRejectsNullSpecification()
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Specs.Null", (object[] _) => (string[])null!).Execute();
        var strategy = new CreateMacroCommandStrategy("Specs.Null");
        Assert.Throws<Exception>(() => strategy.Resolve([]));
    }

    [Fact]
    public void RegisteredFactoryFailureKeepsItsOriginalException()
    {
        var error = new InvalidOperationException("factory");
        Ioc.Resolve<App.ICommand>("IoC.Register", "Specs.Fault", (Func<object[], object>)(_ => throw error)).Execute();
        var strategy = new CreateMacroCommandStrategy("Specs.Fault");
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => strategy.Resolve([])));
    }

    [Fact]
    public void Resolve_Throws_When_Spec_Returns_EmptyArray()
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Specs.Macro.Empty", (Func<object[], object>)(_ => Array.Empty<string>())).Execute();
        var strategy = new CreateMacroCommandStrategy("Specs.Macro.Empty");
        Assert.Throws<Exception>(() => strategy.Resolve(Array.Empty<object>()));
    }
}
