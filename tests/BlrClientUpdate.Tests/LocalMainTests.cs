using System.IO;
using System.Net;
using System.Net.Sockets;
using BlrClientUpdate.Launcher;
using Xunit;

namespace BlrClientUpdate.Tests;

/// <summary>Localhost. What the server answers is tested in <c>local-main/test_local_main.py</c>.</summary>
public sealed class LocalMainTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("blr-local-main-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1:9000", true)]
    [InlineData("127.0.0.1:19000", false)]
    [InlineData("au-main.blr-au.com", false)]
    public void IsLocal_IsThisPcOnTheUsualPort(string target, bool expected) =>
        Assert.Equal(expected, LocalMain.IsLocal(target));

    [Fact]
    public async Task Start_UsesTheMainServerThatAlreadyRunsHere()
    {
        using var other = new TcpListener(IPAddress.Loopback, 9010);
        other.Start();
        var local = new LocalMain(_dir, () => throw new InvalidOperationException("must not start another one"));

        Assert.Equal("127.0.0.1", await local.StartAsync("127.0.0.1"));

        // The server of another launcher holds its lock file open.
        Directory.CreateDirectory(Path.Combine(_dir, "data"));
        using (File.Open(Path.Combine(_dir, "data", "running.lock"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.Equal(LocalMain.GameHost, await local.StartAsync("127.0.0.1"));
        }
    }

    [Fact]
    public async Task Start_SaysWhenTheServerIsNotInThisBuild()
    {
        var local = new LocalMain(_dir, static () => null);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => local.StartAsync("127.0.0.1"));
        Assert.Contains("without the local server", error.Message);
    }

    [Fact]
    public async Task Stop_EndsTheServerThatThisLauncherStarted()
    {
        if (typeof(LocalMain).Assembly.GetManifestResourceStream("local-main.zip") is null)
        {
            return;     // built without local-main/package.py
        }

        var local = new LocalMain(_dir);
        Assert.Null(await local.FindAsync("127.0.0.1"));
        local.Stop();       // nothing runs yet

        for (int round = 0; round < 2; round++)
        {
            Assert.Equal(LocalMain.GameHost, await local.StartAsync("127.0.0.1"));
            Assert.True(local.CanStop);
            Assert.Equal(LocalMain.GameHost, await new LocalMain(_dir).FindAsync("127.0.0.1"));

            local.Stop();
            Assert.False(local.CanStop);
            Assert.Null(await local.FindAsync("127.0.0.1"));
        }
    }

    [Fact]
    public void LaunchArguments_LoadCopiedMapsOnLocalhostOnly()
    {
        static string Arguments(bool localMaps) => GameLauncher.BuildLaunchArguments(
            hasProxyDll: true, LocalMain.GameHost, "Localhost", userArgs: "", localMaps: localMaps);

        Assert.Equal("-Region=0 -serverurl=127.0.1.1 -servername=\"Localhost\" -localmaps", Arguments(true));
        Assert.DoesNotContain("-localmaps", Arguments(false));
    }
}
