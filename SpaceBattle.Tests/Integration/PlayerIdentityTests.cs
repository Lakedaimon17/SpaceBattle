using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class PlayerIdentityTests : ScopedTest
{
    private static object CurrentScope => Ioc.Resolve<object>("IoC.Scope.Current");

    [Fact]
    public void TheDefaultRegistrationSharesOneStoreWithinTheServiceScope()
    {
        IPlayerIdentity? directory = null;
        var service = new LocalParticipation(() =>
        {
            directory = Ioc.Resolve<IPlayerIdentity>("Participation.Identity");
            Assert.Same(directory, Ioc.Resolve<IPlayerIdentity>("Participation.Identity"));
        });
        var id = service.Register("pilot", "pass");
        Assert.Equal(id, directory!.Verify("pilot", "pass"));
    }

    [Fact]
    public void FailedSetupRestoresTheCallingScope()
    {
        var caller = CurrentScope;
        Assert.Throws<IOException>(() => new LocalParticipation(() => throw new IOException()));
        Assert.Same(caller, CurrentScope);
    }

    [Fact]
    public void RegistrationAndRepeatedLoginKeepDistinctStablePlayerIds()
    {
        var caller = CurrentScope;
        var service = new LocalParticipation();
        var first = service.Register("Пилот", " a shared password ");
        var second = service.Register("пилот", " a shared password ");
        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        Assert.NotEqual(first, second);

        var player = service.Login("Пилот", " a shared password ");
        var other = service.Login("пилот", " a shared password ");
        var again = service.Login("Пилот", " a shared password ");
        Assert.Equal(first, player.PlayerId);
        Assert.Equal(second, service.RequirePlayer(other));
        Assert.NotSame(player, again);
        Assert.Equal(first, service.RequirePlayer(again));
        Assert.Equal(first, service.RequirePlayer(player));
        Assert.Same(caller, CurrentScope);
    }

    [Fact]
    public void DuplicateDoesNotReplaceCredentialsAndInvalidLoginsGiveTheSameError()
    {
        var caller = CurrentScope;
        var service = new LocalParticipation();
        var id = service.Register("pilot", " original ");
        Assert.Throws<InvalidOperationException>(() => service.Register("pilot", "replacement"));
        var wrong = Assert.Throws<UnauthorizedAccessException>(() => service.Login("pilot", "replacement"));
        var unknown = Assert.Throws<UnauthorizedAccessException>(() => service.Login("new", "replacement"));
        Assert.Equal(wrong.Message, unknown.Message);
        Assert.DoesNotContain("replacement", wrong.ToString());
        Assert.Throws<UnauthorizedAccessException>(() => service.Login("pilot", "original"));
        Assert.Same(caller, CurrentScope);
        Assert.Equal(id, service.Login("pilot", " original ").PlayerId);
        Assert.NotEqual(id, service.Register("new", "replacement"));
    }

    [Theory]
    [InlineData(null, "pass")]
    [InlineData("", "pass")]
    [InlineData("  ", "pass")]
    [InlineData("pilot", null)]
    [InlineData("pilot", "")]
    [InlineData("pilot", "  ")]
    public void MissingCredentialsAreRejectedBeforeCallingTheProvider(string? login, string? password)
    {
        var caller = CurrentScope;
        var service = WithProvider(new TestIdentity());
        Assert.ThrowsAny<ArgumentException>(() => service.Register(login!, password!));
        Assert.ThrowsAny<ArgumentException>(() => service.Login(login!, password!));
        Assert.Same(caller, CurrentScope);
    }

    [Fact]
    public void EqualNamesInDifferentServicesHaveIndependentCredentials()
    {
        var a = new LocalParticipation();
        var b = new LocalParticipation();
        var first = a.Register("pilot", "first");
        Assert.Throws<UnauthorizedAccessException>(() => b.Login("pilot", "first"));
        var second = b.Register("pilot", "second");
        Assert.NotEqual(first, second);
        Assert.Throws<UnauthorizedAccessException>(() => a.Login("pilot", "second"));
        Assert.Equal(first, a.Login("pilot", "first").PlayerId);
        Assert.Equal(second, b.Login("pilot", "second").PlayerId);
    }

    [Fact]
    public void GamePermissionsRemainLocalAndClosingGamesKeepsTheAccount()
    {
        var service = new LocalParticipation();
        var id = service.Register("pilot", "valid");
        var player = service.Login("pilot", "valid");
        var games = new LocalGames();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var ship = Guid.NewGuid();
        void AddShip()
        {
            var item = new Dictionary<string, object>
            {
                ["Owner"] = id, ["Position"] = new Vector(0, 0), ["Velocity"] = new Vector(1, 0)
            };
            Ioc.Resolve<ICommand>("Game.Registry.Add", ship, item).Execute();
        }

        games.Create(a, AddShip);
        games.Create(b, () =>
        {
            AddShip();
            Func<object[], object> grant = args => new Dictionary<string, IEnumerable<string>>
            {
                [ship.ToString()] = Equals(args[0], id) ? ["Move"] : []
            };
            Ioc.Resolve<App.ICommand>("IoC.Register", "Authorization.GetPermissions", grant).Execute();
        });
        var move = new LocalOrder(service.RequirePlayer(player), "Move", ship);
        var refused = games.Advance(a, move);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(refused.Rejections));
        Assert.Equal(new Vector(0, 0), refused.Positions[ship]);
        games.Finish(a);
        Assert.Equal(new Vector(1, 0), games.Advance(b, move).Positions[ship]);
        games.Finish(b);
        Assert.Equal(id, service.RequirePlayer(player));
        Assert.Equal(id, service.Login("pilot", "valid").PlayerId);
    }

    private sealed class TestIdentity : IPlayerIdentity
    {
        public string Register(string login, string password) => throw new IOException("Registration failed.");

        public string? Verify(string login, string password) => (login, password) switch
        {
            ("existing", "pass") => "fixed-id",
            ("blank", "pass") => " ",
            _ => throw new IOException("Verification failed.")
        };
    }

    private static LocalParticipation WithProvider(IPlayerIdentity provider) => new(() =>
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Identity", (object[] _) => provider).Execute());

    [Fact]
    public void ForeignContextIsRejectedEvenWhenBothProvidersReturnTheSameId()
    {
        var a = WithProvider(new TestIdentity());
        var b = WithProvider(new TestIdentity());
        var first = a.Login("existing", "pass");
        var second = b.Login("existing", "pass");
        Assert.Equal(first.PlayerId, second.PlayerId);
        Assert.Throws<UnauthorizedAccessException>(() => a.RequirePlayer(second));
        Assert.Throws<UnauthorizedAccessException>(() => b.RequirePlayer(first));
        Assert.Throws<ArgumentNullException>(() => b.RequirePlayer(null!));
        Assert.Equal("fixed-id", a.RequirePlayer(first));
    }

    [Fact]
    public void ProviderErrorsRestoreTheCallerAndDoNotReplaceAnotherServicesProvider()
    {
        var caller = CurrentScope;
        var a = new LocalParticipation();
        var b = WithProvider(new TestIdentity());
        var id = a.Register("existing", "pass");
        Assert.Throws<IOException>(() => b.Register("unknown", "pass"));
        Assert.Same(caller, CurrentScope);
        Assert.Throws<IOException>(() => b.Login("unknown", "pass"));
        Assert.Same(caller, CurrentScope);
        Assert.Throws<InvalidOperationException>(() => b.Login("blank", "pass"));
        Assert.Equal("fixed-id", b.Login("existing", "pass").PlayerId);
        Assert.Equal(id, a.Login("existing", "pass").PlayerId);
        Assert.Same(caller, CurrentScope);
    }
}
