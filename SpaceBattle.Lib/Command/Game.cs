using System.Diagnostics;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command
{
    public class Game : ICommand
    {
        private readonly object _scope;
        private readonly Stopwatch _stopwatch;

        public Game(object scope)
        {
            _scope = scope;
            _stopwatch = new Stopwatch();
        }

        public void Execute()
        {
            _stopwatch.Reset();
            using var entered = GameScopes.Enter(_scope);

            var commandsTime = Ioc.Resolve<TimeSpan>("Command.Time");

            while (Ioc.Resolve<Func<int>>("Game.Queue.Count")() > 0 && _stopwatch.Elapsed <= commandsTime)
            {
                _stopwatch.Start();
                var cmd = Ioc.Resolve<ICommand>("Game.Queue.Take");
                ExecuteCommand(cmd);
                _stopwatch.Stop();
            }
        }

        internal static Exception? ExecuteCommand(ICommand command, Action? rollback = null)
        {
            try
            {
                command.Execute();
                return null;
            }
            catch (Exception error)
            {
                rollback?.Invoke();
                Ioc.Resolve<ICommand>("ExceptionHandler", error, command).Execute();
                return error;
            }
        }
    }
}
