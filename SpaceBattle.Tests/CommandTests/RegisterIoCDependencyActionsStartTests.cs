using System;
using System.Collections.Generic;
using Moq;
using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;
using Xunit;

public class RegisterIoCDependencyActionsStartTests : ScopedTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegisterIoCDependencyActionsStart_Should_Resolve_And_Execute_Without_Errors(bool viaRegistration)
    {
        var mockReceiver = new Mock<ICommandReceiver>();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Commands.Move",
            (Func<object[], object>)(_ => new Mock<ICommand>().Object)).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Commands.CommandInjectable",
            (Func<object[], object>)(_ => new CommandInjectableCommand())).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Receiver", (object[] _) => mockReceiver.Object).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Actions.StepReady", (object[] _) => (object)true).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Action.Key", (object[] args) => $"Commands.{args[0]}").Execute();
        new RegisterIoCDependencyActionsStop().Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue.Withdraw", (object[] _) => (Action<ICommand>)(_ => { })).Execute();
        var sent = new List<ICommand>();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Commands.Send", (object[] args) =>
        {
            Assert.Same(mockReceiver.Object, args[1]);
            var outgoing = (ICommand)args[0];
            sent.Add(outgoing);
            return new SendCommand(outgoing, (ICommandReceiver)args[1]);
        }).Execute();
        new RegisterIoCDependencyActionsStart().Execute();

        var gameObject = new Dictionary<string, object>
        {
            ["Receiver"] = mockReceiver.Object
        };
        string cmdType = "Move";

        var command = viaRegistration
            ? Ioc.Resolve<ICommand>("Actions.Start", gameObject, cmdType)
            : new StartCommand(gameObject, cmdType);

        Assert.NotNull(command);
        Assert.IsType<StartCommand>(command);
        command.Execute();

        var shell = Assert.IsType<CommandInjectableCommand>(gameObject["repeatableMove"]);
        Assert.Same(shell, Assert.Single(sent));
        mockReceiver.Verify(receiver => receiver.Receive(shell), Times.Once);
        shell.Execute();
        mockReceiver.Verify(receiver => receiver.Receive(shell), Times.Exactly(2));
    }

    
    [Fact]
    public void StartCommand_Constructor_Throws_WhenReceiverKeyMissing()
    {
        var gameObject = new Dictionary<string, object>(); 
        Assert.Throws<InvalidOperationException>(() => new StartCommand(gameObject, "Move"));
    }

    [Fact]
    public void StartCommand_Constructor_Throws_WhenReceiverValueIsWrongType()
    {
        var gameObject = new Dictionary<string, object>
        {
            ["Receiver"] = "not a receiver" 
        };
        Assert.Throws<InvalidOperationException>(() => new StartCommand(gameObject, "Move"));
    }
}
