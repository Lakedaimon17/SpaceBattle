namespace SpaceBattle.Lib;

// One journal per game. Each execution owns its undo list, including a scheduled step's send.
internal sealed class ActionJournal(Action stop)
{
    private sealed class Operation
    {
        internal Stack<Action> Undo { get; } = new();
        internal Action? Commit;
    }

    private Operation? _current;

    internal bool Active => _current != null;

    internal void Record(Action undo) => _current?.Undo.Push(undo);

    internal void OnCommit(Action commit) => _current!.Commit += commit;

    internal void Execute(Action execute)
    {
        var caller = _current;
        var changes = _current = new Operation();
        try
        {
            execute();
            changes.Commit?.Invoke();
        }
        catch (Exception failure)
        {
            _current = null;
            List<Exception> errors = [failure];
            while (changes.Undo.TryPop(out var undo))
            {
                try { undo(); }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count == 1) throw;
            stop();
            throw new ActionRollbackException(errors);
        }
        finally { _current = caller; }
    }
}

internal sealed class ActionRollbackException(IEnumerable<Exception> errors)
    : AggregateException("The action and its rollback failed.", errors);
