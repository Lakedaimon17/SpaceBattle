using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class PlayerProgramTests : ScopedTest
{
    private static object CurrentScope => Ioc.Resolve<object>("IoC.Scope.Current");

    [Fact]
    public void OwnerCanReadBothVersionsAfterLoggingInAgain()
    {
        var caller = CurrentScope;
        var service = new LocalParticipation();
        var id = service.Register("pilot", "pass");
        var pilot = service.Login("pilot", "pass");
        Assert.Null(service.GetLatestProgram(pilot));

        const string firstSource = "  # шаг\r\nraise Exception('do not run')\r\n";
        var first = service.UploadProgram(pilot, "Python", firstSource);
        var second = service.UploadProgram(pilot, "JavaScript", "throw Error('do not run');");
        Assert.Equal(id, first.PlayerId);
        Assert.Equal(id, second.PlayerId);
        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(1, first.Number);
        Assert.Equal(2, second.Number);
        Assert.Equal("python", first.Language);
        Assert.Equal("javascript", second.Language);
        var again = service.Login("pilot", "pass");
        Assert.Equal(firstSource, service.GetProgram(again, first.Id).Source);
        Assert.Equal(second.Source, service.GetProgram(again, second.Id).Source);
        Assert.Equal(second.Id, service.GetLatestProgram(again)!.Id);
        Assert.Same(caller, CurrentScope);
    }

    [Fact]
    public void AnotherPlayerCannotReadOrOverwriteTheOriginalProgram()
    {
        var service = new LocalParticipation();
        service.Register("one", "pass");
        service.Register("two", "pass");
        var one = service.Login("one", "pass");
        var two = service.Login("two", "pass");
        var original = service.UploadProgram(one, "python", "pass");
        Assert.Throws<UnauthorizedAccessException>(() => service.GetProgram(two, original.Id));
        Assert.Null(service.GetLatestProgram(two));
        Assert.Throws<KeyNotFoundException>(() => service.GetProgram(one, Guid.NewGuid()));

        var other = service.UploadProgram(two, "python", "pass");
        Assert.Equal(1, other.Number);
        Assert.NotEqual(original.Id, other.Id);
        Assert.Equal(two.PlayerId, other.PlayerId);
        Assert.Equal(original.Id, service.GetLatestProgram(one)!.Id);
        Assert.Throws<UnauthorizedAccessException>(() => service.GetProgram(one, other.Id));
    }

    // Isolate validation from credential hashing. Both catalogs can issue the same player ID.
    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => throw new NotSupportedException();
        public string Verify(string login, string password) => "pilot-id";
    }

    private static LocalParticipation Create(Action? configure = null) => new(() =>
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Identity", (object[] _) => new Identity()).Execute();
        configure?.Invoke();
    });

    [Fact]
    public void ForeignContextIsRejectedBeforeValidationEvenWithTheSamePlayerId()
    {
        var a = Create();
        int calls = 0;
        var b = Create(() => ProgramValidators.Register("test", _ => calls++));
        var one = a.Login("pilot", "pass");
        var two = b.Login("pilot", "pass");
        var version = b.UploadProgram(two, "test", "source");
        Assert.Equal(one.PlayerId, two.PlayerId);
        Assert.Throws<UnauthorizedAccessException>(() => b.UploadProgram(one, "test", "other"));
        Assert.Throws<UnauthorizedAccessException>(() => b.GetProgram(one, version.Id));
        Assert.Throws<UnauthorizedAccessException>(() => b.GetLatestProgram(one));
        Assert.Throws<KeyNotFoundException>(() => a.GetProgram(one, version.Id));
        Assert.Null(a.GetLatestProgram(one));
        Assert.Equal(version.Id, b.GetLatestProgram(two)!.Id);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(null, "pass")]
    [InlineData(" ", "pass")]
    [InlineData("python", null)]
    [InlineData("python", "")]
    [InlineData("javascript", " \t\r\n")]
    [InlineData("python", "pass\0")]
    [InlineData("unknown", "pass")]
    public void InvalidUploadsKeepThePreviousVersionAndDoNotConsumeANumber(string? language, string? source)
    {
        var caller = CurrentScope;
        var service = Create();
        var player = service.Login("pilot", "pass");
        var v1 = service.UploadProgram(player, "python", "pass");
        Assert.ThrowsAny<ArgumentException>(() => service.UploadProgram(player, language!, source!));
        Assert.Same(caller, CurrentScope);
        Assert.Equal(v1.Id, service.GetLatestProgram(player)!.Id);
        var v2 = service.UploadProgram(player, "python", "pass");
        Assert.Equal(2, v2.Number);
        Assert.NotEqual(v1.Id, v2.Id);
    }

    [Fact]
    public void SourceLimitCountsUtf8BytesAndInvalidUnicodeIsRejected()
    {
        var service = Create();
        var player = service.Login("pilot", "pass");
        Assert.ThrowsAny<ArgumentException>(() => service.UploadProgram(player, "python", "\ud800"));
        Assert.Null(service.GetLatestProgram(player));
        var source = "//" + new string('я', 32_767);
        var accepted = service.UploadProgram(player, "javascript", source);
        Assert.Equal(1, accepted.Number);
        Assert.ThrowsAny<ArgumentException>(() => service.UploadProgram(player, "javascript", source + "a"));
        Assert.Equal(source, service.GetLatestProgram(player)!.Source);
    }

    [Fact]
    public void ReplacingOneLanguageKeepsTheCommonTextLimitsAndOtherCatalogsUnchanged()
    {
        int calls = 0;
        var a = Create();
        var b = Create(() => ProgramValidators.Register("Python", source =>
        {
            calls++;
            if (!source.StartsWith("# pilot", StringComparison.Ordinal))
                throw new FormatException("Missing header.");
        }));
        var one = a.Login("pilot", "pass");
        var two = b.Login("pilot", "pass");
        const string header = "# pilot\n";
        Assert.Equal("pass", a.UploadProgram(one, "python", "pass").Source);
        Assert.Throws<FormatException>(() => b.UploadProgram(two, "python", "pass"));
        Assert.ThrowsAny<ArgumentException>(() => b.UploadProgram(two, "python", header + new string('a', 65_536)));
        Assert.ThrowsAny<ArgumentException>(() => b.UploadProgram(two, "python", header + '\0'));
        Assert.Null(b.GetLatestProgram(two));
        Assert.Equal(1, b.UploadProgram(two, "python", header + "pass").Number);
        Assert.Equal(2, b.UploadProgram(two, "javascript", "void 0;").Number);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void BadValidatorRegistrationRestoresTheCaller()
    {
        var caller = CurrentScope;
        Assert.Throws<ArgumentNullException>(() => Create(() => ProgramValidators.Register("test", null!)));
        Assert.Throws<ArgumentException>(() => Create(() => ProgramValidators.Register(" ", _ => { })));
        Assert.Same(caller, CurrentScope);
    }

    [Fact]
    public void ANewFormatIsLocalAndValidatorFailureRestoresTheCallingScope()
    {
        var caller = CurrentScope;
        var a = Create();
        object? configured = null;
        int calls = 0;
        var b = Create(() =>
        {
            configured = CurrentScope;
            ProgramValidators.Register("route", source =>
            {
                Assert.Same(configured, CurrentScope);
                calls++;
                if (source != "WAIT") throw new FormatException("Expected WAIT.");
            });
        });
        var first = a.Login("pilot", "pass");
        var second = b.Login("pilot", "pass");
        Assert.Throws<ArgumentException>(() => a.UploadProgram(first, "route", "WAIT"));
        Assert.Null(a.GetLatestProgram(first));
        var accepted = b.UploadProgram(second, "ROUTE", "WAIT");
        Assert.Equal("route", accepted.Language);
        Assert.Same(caller, CurrentScope);
        Assert.Throws<FormatException>(() => b.UploadProgram(second, "route", "bad"));
        Assert.Same(caller, CurrentScope);
        Assert.Equal(accepted.Id, b.GetLatestProgram(second)!.Id);
        Assert.Equal(2, b.UploadProgram(second, "python", "pass").Number);
        Assert.Equal(1, a.UploadProgram(first, "python", "pass").Number);
        Assert.Equal(2, calls);
    }
}
