using System.Security.Cryptography;

namespace SpaceBattle.Tests;

public class RegistrationTests : ScopedTest
{
    [Fact]
    public void OriginalAssembliesAreLoadedFromTheApplicationDirectory()
    {
        void Verify(Type exportedType, string name, Version version, string hash)
        {
            var assembly = exportedType.Assembly;
            Assert.Equal(name, assembly.GetName().Name);
            Assert.Equal(version, assembly.GetName().Version);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, name + ".dll"), assembly.Location);
            Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))));
        }

        Verify(typeof(App.Ioc), "core", new Version(0, 1, 0, 0),
            "A2042433420A27968792FABEB606A3C99C7D5549CE120BE2E64958A6466F7132");
        Verify(typeof(App.Scopes.InitCommand), "scopes", new Version(1, 0, 0, 0),
            "F752B95CB5226E81EE0ECBFFC2A456C94DEF9EA3F49283E3AAC0E72B4552E6E4");
    }

    [Fact]
    public void RegisterPublishesOnlyOnExecuteAndRejectsDuplicate()
    {
        const string key = "Test.Deferred";
        var registration = Ioc.Resolve<App.ICommand>("IoC.Register", key,
            (object[] _) => "first");

        Assert.ThrowsAny<Exception>(() => Ioc.Resolve<string>(key));
        registration.Execute();
        Assert.Equal("first", Ioc.Resolve<string>(key));
        var duplicate = Ioc.Resolve<App.ICommand>("IoC.Register", key, (object[] _) => "second");
        Assert.Throws<ArgumentException>(() => duplicate.Execute());
        Assert.Equal("first", Ioc.Resolve<string>(key));
    }
}
