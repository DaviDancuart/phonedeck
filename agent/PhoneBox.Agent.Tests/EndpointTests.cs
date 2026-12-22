using PhoneBox.Agent;
using Xunit;

public sealed class EndpointTests
{
    [Fact]
    public void DefaultsAndIsolatedInstancesHaveDistinctUrlsAndMutexes()
    {
        var standard = AgentEndpoint.FromArgs([]);
        var isolated = AgentEndpoint.FromArgs(["--config", "test.json", "--port", "18765"]);
        Assert.Equal(8765, standard.Port);
        Assert.Equal(@"Local\PhoneDeck.Agent", standard.MutexName);
        Assert.Equal("http://127.0.0.1:18765/", isolated.SettingsUrl);
        Assert.NotEqual(standard.MutexName, isolated.MutexName);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("not-a-port")]
    [InlineData("8765; command")]
    [InlineData("6000")]
    [InlineData("10080")]
    public void InvalidPortsAreRejected(string value) => Assert.Throws<ArgumentException>(() => AgentEndpoint.FromArgs(["--port", value]));

    [Theory]
    [InlineData(1024, true)]
    [InlineData(65535, true)]
    [InlineData(18765, true)]
    [InlineData(1023, false)]
    [InlineData(65536, false)]
    // browsers refuse these (the Fetch Standard's bad ports): the settings page could not open there
    [InlineData(1719, false)]
    [InlineData(2049, false)]
    [InlineData(5060, false)]
    [InlineData(6000, false)]
    [InlineData(6667, false)]
    [InlineData(10080, false)]
    public void ValidPortsAreInRangeAndOpenInABrowser(int port, bool expected) => Assert.Equal(expected, AgentEndpoint.Valid(port));

    [Fact]
    public void ADevelopmentAgentOnTheDefaultPortHasALockOfItsOwn()
    {
        // the installed agent may run on another port: --port 8765 must not stop at its lock and open a page that is not there
        var development = AgentEndpoint.FromArgs(["--port", "8765"]);
        Assert.Equal(@"Local\PhoneDeck.Agent.8765", development.MutexName);
        Assert.NotEqual(AgentEndpoint.FromArgs([], () => 18765).MutexName, development.MutexName);
    }

    private static string? SaveError(string json, int[]? ours = null, string? problem = null, string? program = null) =>
        AgentEndpoint.SaveError(json, ours ?? [8765], _ => problem, _ => program);

    [Theory]
    [InlineData("""{ "port": "18765" }""")]
    [InlineData("""{ "port": null }""")]
    [InlineData("""{ "port": 18765.5 }""")]
    [InlineData("""{ "port": 80 }""")]
    [InlineData("""{ "port": 6000 }""")]
    [InlineData("""{ "port": 18765, "Port": "x" }""")]
    public void ASaveWithABadPortIsRefused(string json) => Assert.StartsWith("The local port must be between 1024 and 65535", SaveError(json));

    [Theory]
    [InlineData("""{ "port": 18765 }""")]
    [InlineData("""{ "deviceSerial": null }""")]
    [InlineData("not json")]
    public void ASaveWithAFreePortOrNoneIsAccepted(string json) => Assert.Null(SaveError(json));

    [Fact]
    public void ASaveWithATakenPortNamesWhatHoldsIt()
    {
        Assert.Equal("Port 18765 is used by Code (PID 23788): choose another local port",
            SaveError("""{ "port": 18765 }""", problem: "in-use", program: "Code (PID 23788)"));
        Assert.Equal("Port 18765 is used by another program: choose another local port",
            SaveError("""{ "port": 18765 }""", problem: "in-use"));
        Assert.Equal("Port 18765 is reserved by the system: choose another local port",
            SaveError("""{ "port": 18765 }""", problem: "reserved"));
        Assert.Equal("Port 18765 is used by Code (PID 23788): choose another local port",
            SaveError("""{ "port": 18765 }""", problem: "reserved", program: "Code (PID 23788)"));
        Assert.Null(SaveError("""{ "port": 18765 }""", problem: "failed"));
    }

    [Fact]
    public void ThePortsOfTheAgentItselfAreNotChecked()
    {
        // the agent holds the port it runs on, and its Wi-Fi and USB ones; one already saved was checked when it was saved
        Assert.Null(SaveError("""{ "port": 8765 }""", problem: "in-use"));
        Assert.Null(SaveError("""{ "port": 18765 }""", ours: [8765, 18765], problem: "in-use"));
        Assert.Null(SaveError("""{ "port": 8766 }""", ours: [8765, 8765, 41234, 8766], problem: "in-use", program: "PhoneBox.Agent (PID 4242)"));
        Assert.Equal("Port 18765 is used by Code (PID 23788): choose another local port",
            SaveError("""{ "port": 18765 }""", ours: [8765, 8765, 41234, 8766], problem: "in-use", program: "Code (PID 23788)"));
    }

    [Fact]
    public void MissingAndRepeatedPortsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => AgentEndpoint.FromArgs(["--port"]));
        Assert.Throws<ArgumentException>(() => AgentEndpoint.FromArgs(["--port", "18765", "--port", "18766"]));
    }

    [Fact]
    public void TheInstalledAgentUsesTheSavedPortAndKeepsItsLock()
    {
        var saved = AgentEndpoint.FromArgs(["--config", "test.json"], () => 18765);
        Assert.Equal(18765, saved.Port);
        Assert.False(saved.FromArgument);
        Assert.Equal("http://127.0.0.1:18765/", saved.SettingsUrl);
        // the lock is the installed agent's whatever its port: a second launch after a port change must find it
        Assert.Equal(@"Local\PhoneDeck.Agent", saved.MutexName);
    }

    [Fact]
    public void PortArgumentWinsAndTheSavedPortIsNotRead()
    {
        var development = AgentEndpoint.FromArgs(["--port", "18766"], () => throw new InvalidOperationException("read"));
        Assert.Equal(18766, development.Port);
        Assert.True(development.FromArgument);
        Assert.Equal(@"Local\PhoneDeck.Agent.18766", development.MutexName);
        // beside an installed agent that saved 18766, the development agent still has a lock of its own
        Assert.NotEqual(AgentEndpoint.FromArgs([], () => 18766).MutexName, development.MutexName);
    }

    [Theory]
    [InlineData("""{ "port": 18765 }""", 18765)]
    [InlineData("""{ "Port": 18765 }""", 18765)]
    [InlineData("""{ "port": 18765, "port": 18766 }""", 18766)]
    [InlineData("""{ "port": 18765, "port": "x" }""", 8765)]
    [InlineData("""{ "deviceSerial": null }""", 8765)]
    [InlineData("""{ "port": 1023 }""", 8765)]
    [InlineData("""{ "port": 65536 }""", 8765)]
    [InlineData("""{ "port": "18765" }""", 8765)]
    [InlineData("""{ "port": 18765.5 }""", 8765)]
    [InlineData("""{ "port": null }""", 8765)]
    [InlineData("[18765]", 8765)]
    [InlineData("not json", 8765)]
    [InlineData("""
        {
          // comments and a trailing comma, as in config.default.json
          "port": 18765,
        }
        """, 18765)]
    public void SavedPortIsReadLikeTheSettings(string json, int expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-port-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        try { Assert.Equal(expected, AgentEndpoint.SavedPort(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SavedPortWithoutASettingsFileIsTheDefault() =>
        Assert.Equal(8765, AgentEndpoint.SavedPort(Path.Combine(Path.GetTempPath(), $"phonebox-missing-{Guid.NewGuid():N}", "config.json")));

    [Theory]
    [InlineData("""{ "port": 18765 }""", 18765)]
    [InlineData("""{ "port": 80 }""", 8765)]
    [InlineData("""{ "port": 70000 }""", 8765)]
    [InlineData("""{ "port": 6000 }""", 8765)]
    [InlineData("""{ "port": "x" }""", 8765)]
    [InlineData("""{ "port": "18765" }""", 8765)]
    [InlineData("""{ "port": null }""", 8765)]
    [InlineData("""{ "port": 18765.5 }""", 8765)]
    [InlineData("""{ "port": [18765] }""", 8765)]
    [InlineData("{}", 8765)]
    public void ConfigStoreNormalizesThePortAsSavedPortReadsIt(string json, int expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-port-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        try
        {
            Assert.Equal(expected, new ConfigStore(path).Get().Port);
            Assert.Equal(expected, AgentEndpoint.SavedPort(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("\"x\"")]
    [InlineData("null")]
    [InlineData("{ \"n\": 1 }")]
    public void ABadPortDoesNotCostTheRestOfTheSettings(string port)
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-port-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""{ "port": {{port}}, "adbPath": "/opt/adb", "libreHardwareMonitorPort": 8086 }""");
        try
        {
            var c = new ConfigStore(path).Get();
            Assert.Equal(8765, c.Port);
            Assert.Equal("/opt/adb", c.AdbPath);
            Assert.Equal(8086, c.LibreHardwareMonitorPort);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ThePhoneDoesNotGetTheLocalPort()
    {
        var phone = System.Text.Json.JsonSerializer.SerializeToElement(new AgentConfig { Port = 18765 }.ToPublic(), ConfigStore.WriteOpts);
        Assert.False(phone.TryGetProperty("port", out _));
    }

    [Fact]
    public void RestartPreservesTheConfigPathAndPortAsSeparateArguments()
    {
        var info = AppRestart.StartInfo("PhoneDeckAgent.exe", ["--config", "C:/test folder/config.json", "--port", "18765", "--restart"]);
        Assert.Equal(new[] { "--config", "C:/test folder/config.json", "--port", "18765", "--restart" }, info.ArgumentList);
        Assert.False(info.UseShellExecute);
        var hosted = AppRestart.StartInfo("dotnet", ["--port", "18765"]);
        Assert.EndsWith("PhoneDeckAgent.dll", hosted.ArgumentList[0]);
    }

    [Theory]
    // the saved port applies at the restart, and so does the Wi-Fi port: a save may hand the old local port to Wi-Fi
    [InlineData("""{"port":18765,"lan":{"enabled":true,"port":8765}}""", 18765)]
    [InlineData("""{"lan":{"enabled":true}}""", 8765)]
    [InlineData("""{"port":18765,"PORT":19765}""", 19765)]
    // a bad port is refused by SaveError first; here it leaves the running one
    [InlineData("""{"port":"x"}""", 9000)]
    [InlineData("not json", 9000)]
    public void ThePortAfterTheRestartIsTheSavedOne(string json, int expected) =>
        Assert.Equal(expected, new AgentEndpoint(9000).PortAfterRestart(json));

    [Fact]
    public void AnAgentStartedWithPortKeepsItAfterTheRestart() =>
        Assert.Equal(18765, AgentEndpoint.FromArgs(["--port", "18765"]).PortAfterRestart("""{"port":19765}"""));

    [Fact]
    public void AWifiPortEqualToTheOldLocalPortIsAcceptedWhenTheSaveMovesTheLocalPort()
    {
        const string json = """{"port":18765,"lan":{"enabled":true,"port":8766}}""";
        Assert.False(Program.LanPortCollidesWithLocal(json, new AgentEndpoint(8766).PortAfterRestart(json)));
        Assert.True(Program.LanPortCollidesWithLocal(json, AgentEndpoint.FromArgs(["--port", "8766"]).PortAfterRestart(json)));
    }
}
