using System;
using System.Collections.Generic;
using SpaceBattle.Lib;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command
{
    public static class AdapterRegistration
    {
        public static void Register()
        {
            LocalGameComposition.Register("Battle.Movement.Capture", args =>
            {
                var target = (IDictionary<string, object>)args[0];
                // A custom step may write the stored position without needing a velocity.
                var motion = target.ContainsKey("Position") && !target.ContainsKey("Velocity")
                    ? new MovingObjectAdapter(target)
                    : Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", target);
                return PositionSnapshot.CaptureMovement(motion);
            });
            Ioc.Resolve<App.ICommand>("IoC.Register", "Adapters.IRotatingObject", (object[] args) =>
            {
                var target = (IDictionary<string, object>)args[0];
                Require<Angle>(target, "Angle");
                Require<Angle>(target, "AngularVelocity");
                return new RotatingAdapter(target);
            }).Execute();
            Ioc.Resolve<App.ICommand>("IoC.Register", "Adapters.IMovingObject", (object[] args) =>
            {
                if (args[0] is not IDictionary<string, object> dict)
                    throw new ArgumentException("Expected IDictionary<string, object>");
                Require<Vector>(dict, "Position");
                Require<Vector>(dict, "Velocity");
                return new MovingObjectAdapter(dict);
            }).Execute();
        }

        private static void Require<T>(IDictionary<string, object> target, string key)
        {
            if (!target.TryGetValue(key, out var value) || value is not T)
                throw new ArgumentException($"Expected {key} of type {typeof(T).Name}.");
        }
    }
}
