namespace SpaceBattle.Lib;

public sealed record PlayerOrder(PlayerContext Context, string Action, Guid ObjectId, params object[] Parameters);
