using Xunit;
using Moq;
using System.Collections.Generic;
using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Tests.CommandTests
{
    public class GameTests : ScopedTest
    {
        private readonly object _scope;
        private readonly Mock<ICommand> _cmd1;
        private readonly Mock<ICommand> _cmd2;
        private readonly Mock<ICommand> _exCmd;
        private readonly Mock<ICommand> _exHandler;
        private readonly Queue<ICommand> _queue;

        public GameTests()
        {
            _scope = GameScopes.Create();
            using var entered = GameScopes.Enter(_scope);

            _cmd1 = new Mock<ICommand>();
            _cmd2 = new Mock<ICommand>();
            _exCmd = new Mock<ICommand>();
            _exCmd.Setup(c => c.Execute()).Throws<System.Exception>();
            _exHandler = new Mock<ICommand>();
            _queue = new Queue<ICommand>();

            Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue.Take", (object[] args) => _queue.Dequeue()).Execute();
            Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue.Count", (object[] args) => (object)(() => _queue.Count)).Execute();
            Ioc.Resolve<App.ICommand>("IoC.Register", "ExceptionHandler", (object[] args) => _exHandler.Object).Execute();
        }

        [Fact]
        public void AllCommandsInGameQueueAreExecuted()
        {
            _queue.Enqueue(_cmd1.Object);
            _queue.Enqueue(_cmd2.Object);
            Ioc.Resolve<App.ICommand>("IoC.Register", "Command.Time", (object[] args) => (object)TimeSpan.FromMilliseconds(400)).Execute();

            var game = new Game(_scope);
            var previous = Ioc.Resolve<object>("IoC.Scope.Current");
            game.Execute();
            Assert.Same(previous, Ioc.Resolve<object>("IoC.Scope.Current"));

            _cmd1.Verify(c => c.Execute(), Times.Once);
            _cmd2.Verify(c => c.Execute(), Times.Once);
        }

        [Fact]
        public void NoCommandsAreExecutedWhenTimeIsUp()
        {
            _queue.Enqueue(_cmd1.Object);
            Ioc.Resolve<App.ICommand>("IoC.Register", "Command.Time", (object[] args) => (object)TimeSpan.FromMilliseconds(-1)).Execute();

            var game = new Game(_scope);
            var previous = Ioc.Resolve<object>("IoC.Scope.Current");
            game.Execute();
            Assert.Same(previous, Ioc.Resolve<object>("IoC.Scope.Current"));

            _cmd1.Verify(c => c.Execute(), Times.Never);
        }

        [Fact]
        public void ExceptionHandlerIsExecutedWhenCommandThrows()
        {
            _queue.Enqueue(_exCmd.Object);
            Ioc.Resolve<App.ICommand>("IoC.Register", "Command.Time", (object[] args) => (object)TimeSpan.FromMilliseconds(400)).Execute();

            var game = new Game(_scope);
            var previous = Ioc.Resolve<object>("IoC.Scope.Current");
            game.Execute();
            Assert.Same(previous, Ioc.Resolve<object>("IoC.Scope.Current"));

            _exHandler.Verify(h => h.Execute(), Times.Once);
        }
    }

    public class EmptyCommand : ICommand
    {
        public void Execute() { }
    }
}
