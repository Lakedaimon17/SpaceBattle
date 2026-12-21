namespace SpaceBattle.Lib.Command
{
    public class Game(object scope) : ICommand
    {
        public void Execute()
        {
            using var entered = GameScopes.Enter(scope);
            QuantumExecutor.ForCurrentGame().ExecuteQueue();
        }

        internal static Exception? ExecuteCommand(ICommand command, Action? execute = null) =>
            Attempt(execute ?? command.Execute, () => command);

        internal static Exception? Attempt(Action execute, Func<ICommand> failedCommand)
        {
            try
            {
                execute();
                return null;
            }
            catch (Exception error)
            {
                Ioc.Resolve<ICommand>("ExceptionHandler", error, failedCommand()).Execute();
                if (error is ActionRollbackException) throw;
                return error;
            }
        }
    }
}
