namespace SpaceBattle.Lib;

public interface IPlayerIdentity
{
    string Register(string login, string password);
    string? Verify(string login, string password);
}
