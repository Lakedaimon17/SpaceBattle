namespace SpaceBattle.Lib;

public static class Matchmaking
{
    internal static void RegisterDefaults(Func<MatchHistory> history, Func<string, MatchProposal, bool> canDecline)
    {
        Register(new FewestMeetingsStrategy());
        RegisterHistory(history);
        RegisterDeclinePolicy(canDecline);
    }

    public static void Register(IMatchStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Match", (object[] _) => strategy).Execute();
    }

    public static void RegisterHistory(Func<MatchHistory> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.History", (object[] _) => read()).Execute();
    }

    public static void RegisterDeclinePolicy(Func<string, MatchProposal, bool> canDecline)
    {
        ArgumentNullException.ThrowIfNull(canDecline);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.CanDecline", (object[] _) => canDecline).Execute();
    }
}
