using SpaceBattle.Lib.Command;
using static SpaceBattle.Lib.RegisterIoCDependencyGameRegistry;

namespace SpaceBattle.Lib;

internal sealed class ContactGroups(BattleTick tick, ReactionRules rules,
    Dictionary<Guid, IDictionary<string, object>> objects)
{
    private sealed record Plan(ContactContext Context, Guid Source, Guid Target, bool Hit, ICommand Command);
    private readonly Dictionary<Guid, IDictionary<string, object>> _registry = Registry();
    private readonly HashSet<Guid> _spent = [];
    private readonly VelocityChanges _velocities = new(tick.Journal);

    private bool Live(Guid id) => ReferenceEquals(objects[id], _registry.GetValueOrDefault(id));
    private bool Replaced(Guid id) => _registry.TryGetValue(id, out var item) && !ReferenceEquals(objects[id], item);

    internal void Execute(IEnumerable<FrameContact> contacts)
    {
        foreach (var group in contacts.GroupBy(c => c.Time))
        {
            var plans = Select(group);
            if (plans.Count == 0) continue;
            if (Apply(plans)) break;
        }
    }

    private List<Plan> Select(IEnumerable<FrameContact> group)
    {
        var selected = new HashSet<Guid>();
        var hits = new SortedDictionary<Guid, Plan>();
        var others = new List<Plan>();
        foreach (var contact in group)
        {
            Guid a = contact.First, b = contact.Second;
            if (!Live(a) || !Live(b)) continue;
            if (DuelProfile.ObjectType(objects[a]) is not string left ||
                DuelProfile.ObjectType(objects[b]) is not string right) continue;
            var context = new ContactContext(contact, objects[a], objects[b]);
            if (!rules.Allows(context, tick.Time)) continue;
            var factory = rules.Find(context, left, right, tick.Time);
            if ((left, right) is ("Projectile", "Ship") or ("Ship", "Projectile"))
            {
                var (shot, target) = left == "Projectile" ? (a, b) : (b, a);
                // Contacts are sorted by both IDs. Only the lowest eligible target gets a factory call.
                if (_spent.Contains(shot) || Equals(DuelProfile.ShipOwner(objects[target]), objects[shot]["Owner"]) ||
                    !selected.Add(shot)) continue;
                if (factory == null)
                {
                    var command = Ioc.Resolve<ICommand>("Battle.Hit", shot, target);
                    hits.Add(shot, new Plan(context, shot, target, true, command));
                    continue;
                }
            }
            if (factory != null)
                others.Add(new Plan(context, a, b, false, factory(context, _velocities)));
        }
        // Preserve the established shot order. Additional reactions use canonical pair order.
        return [.. hits.Values, .. others];
    }

    private bool Apply(List<Plan> plans)
    {
        var hits = new List<(Guid Projectile, Guid Target)>();
        var reactions = new List<FrameContact>();
        ICommand reaction = plans[0].Command;
        void ExecuteGroup()
        {
            _velocities.BeginGroup();
            foreach (var id in plans.SelectMany(p => new[] { p.Source, p.Target }).Distinct())
                tick.Journal.Record(CaptureRemoval(id));
            var hitTargets = new HashSet<Guid>();
            foreach (var plan in plans)
            {
                // Same-time effects concern the original objects, even when another pair removes one.
                if (Replaced(plan.Source) || Replaced(plan.Target)) continue;
                reaction = plan.Command;
                if (plan.Hit)
                {
                    if (!Live(plan.Source)) continue;
                    if (!Live(plan.Target))
                    {
                        if (!hitTargets.Contains(plan.Target)) continue;
                        reaction = Ioc.Resolve<ICommand>("Game.Registry.Delete", plan.Source);
                    }
                }
                reaction.Execute();
                if (plan.Hit)
                {
                    hitTargets.Add(plan.Target);
                    hits.Add((plan.Source, plan.Target));
                }
                else reactions.Add(plan.Context.Contact);
            }
            foreach (var write in _velocities.PrepareWrites(Live))
            {
                reaction = write;
                write.Execute();
            }
        }

        if (Game.Attempt(() => tick.Journal.Execute(ExecuteGroup), () => reaction) != null) return false;
        foreach (var hit in hits) _spent.Add(hit.Projectile);
        return tick.CommitContacts(hits, reactions);
    }
}
