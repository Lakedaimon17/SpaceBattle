using System.Text;

namespace SpaceBattle.Lib;

public static class ProgramValidators
{
    private const string Key = "Participation.ProgramValidator";
    private const int MaxSourceBytes = 65_536;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void RegisterDefaults()
    {
        RegisterText("python");
        RegisterText("javascript");
        Ioc.Resolve<App.ICommand>("IoC.Register", Key, (object[] args) =>
            RequiredDependency.Resolve<Action<string>>($"{Key}.{Code((string)args[0])}")).Execute();
    }

    public static void Register(string language, Action<string> validate)
    {
        ArgumentNullException.ThrowIfNull(validate);
        RegisterText(Code(language), validate);
    }

    private static void RegisterText(string code, Action<string>? extra = null)
    {
        Action<string> validator = source =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            if (source.Contains('\0') || Utf8.GetByteCount(source) > MaxSourceBytes)
                throw new ArgumentException("Expected UTF-8 text without NUL, up to 65536 bytes.", nameof(source));
            extra?.Invoke(source);
        };
        Ioc.Resolve<App.ICommand>("IoC.Register", $"{Key}.{code}", (object[] _) => validator).Execute();
    }

    private static string Code(string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        return language.ToLowerInvariant();
    }

    internal static string Validate(string language, string source)
    {
        var code = Code(language);
        Ioc.Resolve<Action<string>>(Key, code)(source);
        return code;
    }
}
