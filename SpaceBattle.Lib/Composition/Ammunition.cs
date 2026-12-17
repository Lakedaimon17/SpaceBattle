namespace SpaceBattle.Lib;

public interface IMagazine
{
    int Ammo { get; set; }
}

public static class Ammunition
{
    private sealed class SpendRound(IMagazine magazine) : ICommand
    {
        public void Execute()
        {
            var remaining = magazine.Ammo;
            if (remaining <= 0) throw new OrderRejectedException("No ammunition left.");
            magazine.Ammo = remaining - 1;
        }
    }

    public static void Register()
    {
        var generator = Ioc.Resolve<CommandGenerator>("CodeGeneration");
        generator.RegisterAdapter(typeof(IMagazine), generator.PrepareAdapter(typeof(IMagazine)));
        LocalGameComposition.Register("Fire.Compose", args =>
        {
            var magazine = Ioc.Resolve<IMagazine>("Adapters.IMagazine", args[0]);
            _ = magazine.Ammo;
            return Ioc.Resolve<ICommand>("Commands.Macro", new SpendRound(magazine), args[1]);
        });
    }
}
