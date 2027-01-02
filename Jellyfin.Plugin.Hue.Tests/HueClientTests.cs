using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Jellyfin.Plugin.Hue.Configuration;
using Jellyfin.Plugin.Hue.Hue;
using Jellyfin.Plugin.Hue.Tests.Mocks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Hue.Tests;

public class HueClientTests
{
    [Fact]
    public async Task PairAsync_WhenButtonPressed_ReturnsSuccessAndKeys()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var jsonResponse = "[{\"success\":{\"username\":\"test-app-key-abc\",\"clientkey\":\"test-client-key-xyz\"}}]";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse),
            };
        });

        var client = new HueClient(new HttpClient(handler), NullLogger<HueClient>.Instance);
        var result = await client.PairAsync("192.168.1.100");

        Assert.True(result.Success);
        Assert.Equal("test-app-key-abc", result.Username);
        Assert.Equal("test-client-key-xyz", result.ClientKey);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task PairAsync_WhenButtonNotPressed_ReturnsFalseWithError()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var jsonResponse = "[{\"error\":{\"type\":101,\"address\":\"\",\"description\":\"link button not pressed\"}}]";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse),
            };
        });

        var client = new HueClient(new HttpClient(handler), NullLogger<HueClient>.Instance);
        var result = await client.PairAsync("192.168.1.100");

        Assert.False(result.Success);
        Assert.Null(result.Username);
        Assert.Equal("link button not pressed", result.ErrorMessage);
    }

    [Fact]
    public async Task ApplyActionAsync_Play_DispatchesGroupAndLightRequests()
    {
        var handler = new MockHttpMessageHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[]}"),
        });

        var config = new PluginConfiguration
        {
            BridgeIp = "192.168.1.100",
            BridgeUsername = "valid-user",
        };
        PluginTestHelper.CreateMockPlugin(config);

        var client = new HueClient(new HttpClient(handler), NullLogger<HueClient>.Instance);
        var profile = new HueProfile
        {
            TargetGroupIds = new[] { "group-1" },
            TargetLightIds = new[] { "light-1" },
            PlayBrightness = 0,
            PlayTransitionDurationMs = 3000,
            RestoreStateOnStop = false,
        };

        await client.ApplyActionAsync(profile, "Play");

        // Should have sent PUT requests for grouped_light/group-1 and light/light-1
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("grouped_light/group-1", handler.Requests[0].RequestUri?.ToString());
        Assert.Contains("light/light-1", handler.Requests[1].RequestUri?.ToString());
        Assert.Equal("valid-user", handler.Requests[0].Headers.GetValues("hue-application-key").AsContract());
    }

    [Fact]
    public async Task ApplyActionAsync_Resume_WhenResumeSameAsPlay_UsesPlaySettings()
    {
        string capturedBody = string.Empty;
        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.Content != null)
            {
                capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}"),
            };
        });

        var config = new PluginConfiguration
        {
            BridgeIp = "192.168.1.100",
            BridgeUsername = "valid-user",
        };
        PluginTestHelper.CreateMockPlugin(config);

        var client = new HueClient(new HttpClient(handler), NullLogger<HueClient>.Instance);
        var profile = new HueProfile
        {
            TargetGroupIds = new[] { "group-1" },
            PlayBrightness = 15,
            PlayTransitionDurationMs = 2500,
            ResumeSameAsPlay = true,
            ResumeBrightness = 80,
        };

        await client.ApplyActionAsync(profile, "Resume");

        Assert.Single(handler.Requests);
        Assert.Contains("grouped_light/group-1", handler.Requests[0].RequestUri?.ToString());
        Assert.Contains("\"brightness\":15", capturedBody);
        Assert.Contains("\"duration\":2500", capturedBody);
    }

    [Fact]
    public async Task ApplyActionAsync_WhenSceneConfigured_RecallsSceneInsteadOfLightPayload()
    {
        string capturedBody = string.Empty;
        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.Content != null)
            {
                capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}"),
            };
        });

        var config = new PluginConfiguration
        {
            BridgeIp = "192.168.1.100",
            BridgeUsername = "valid-user",
        };
        PluginTestHelper.CreateMockPlugin(config);

        var client = new HueClient(new HttpClient(handler), NullLogger<HueClient>.Instance);
        var profile = new HueProfile
        {
            TargetGroupIds = new[] { "group-1" },
            PlaySceneId = "scene-cinema-123",
            PlayBrightness = 35,
            PlayTransitionDurationMs = 3500,
            RestoreStateOnStop = false,
        };

        await client.ApplyActionAsync(profile, "Play");

        Assert.Single(handler.Requests);
        Assert.Contains("scene/scene-cinema-123", handler.Requests[0].RequestUri?.ToString());
        Assert.Contains("\"action\":\"active\"", capturedBody);
        Assert.Contains("\"duration\":3500", capturedBody);
        Assert.Contains("\"brightness\":35", capturedBody);
    }

    [Fact]
    public async Task ApplyActionAsync_Stop_RestoresOnlyLightsOfTargetedGroups()
    {
        var puts = new List<(string Path, string Body)>();
        var client = CreateBridgeClient(() => 70, puts);
        var roomProfile = new HueProfile { TargetGroupIds = new[] { "grouped-room" } };
        var zoneProfile = new HueProfile { TargetGroupIds = new[] { "grouped-zone" } };

        await client.ApplyActionAsync(roomProfile, "Play", "session-1");
        puts.Clear();
        await client.ApplyActionAsync(roomProfile, "Stop", "session-1");

        // Room children are devices
        var roomPut = Assert.Single(puts);
        Assert.EndsWith("/light/light-1", roomPut.Path);
        Assert.Contains("\"brightness\":70", roomPut.Body);

        await client.ApplyActionAsync(zoneProfile, "Play", "session-1");
        puts.Clear();
        await client.ApplyActionAsync(zoneProfile, "Stop", "session-1");

        // Zone children are lights
        var zonePut = Assert.Single(puts);
        Assert.EndsWith("/light/light-2", zonePut.Path);
    }

    [Fact]
    public async Task ApplyActionAsync_Stop_RestoresOnlyLightsOfPlayedScenes()
    {
        var puts = new List<(string Path, string Body)>();
        var client = CreateBridgeClient(() => 70, puts);
        var profile = new HueProfile
        {
            TargetLightIds = new[] { "light-1" },
            PlaySceneId = "scene-1",
            PauseSceneId = "scene-1",
        };

        await client.ApplyActionAsync(profile, "Play", "session-1");
        puts.Clear();
        await client.ApplyActionAsync(profile, "Stop", "session-1");

        var put = Assert.Single(puts);
        Assert.EndsWith("/light/light-3", put.Path);
    }

    [Fact]
    public async Task ApplyActionAsync_Stop_RestoresSharedLightWhenLastSessionStops()
    {
        var brightness = 70;
        var puts = new List<(string Path, string Body)>();
        var client = CreateBridgeClient(() => brightness, puts);
        var firstProfile = new HueProfile { TargetLightIds = new[] { "light-1" } };
        var secondProfile = new HueProfile { TargetLightIds = new[] { "light-1", "light-2" } };

        await client.ApplyActionAsync(firstProfile, "Play", "session-1");
        brightness = 10;
        await client.ApplyActionAsync(firstProfile, "Play", "session-2");
        await client.ApplyActionAsync(secondProfile, "Play", "session-2");
        puts.Clear();

        // light-1 is still used by session-2
        await client.ApplyActionAsync(firstProfile, "Stop", "session-1");
        await client.ApplyActionAsync(firstProfile, "Stop", "session-2");
        Assert.Empty(puts);

        await client.ApplyActionAsync(secondProfile, "Stop", "session-2");

        // light-1 gets the state it had before the first playback, not the dimmed one
        Assert.Equal(2, puts.Count);
        Assert.Contains("\"brightness\":70", Assert.Single(puts, p => p.Path.EndsWith("/light/light-1", StringComparison.Ordinal)).Body);
        Assert.Contains("\"brightness\":10", Assert.Single(puts, p => p.Path.EndsWith("/light/light-2", StringComparison.Ordinal)).Body);
    }

    [Fact]
    public async Task ReleaseSession_DropsStatesSoNextPlayCapturesAgain()
    {
        var brightness = 70;
        var puts = new List<(string Path, string Body)>();
        var client = CreateBridgeClient(() => brightness, puts);
        var profile = new HueProfile { TargetLightIds = new[] { "light-1" } };

        await client.ApplyActionAsync(profile, "Play", "session-1");
        puts.Clear();
        client.ReleaseSession("session-1");
        Assert.Empty(puts);

        brightness = 40;
        await client.ApplyActionAsync(profile, "Play", "session-1");
        puts.Clear();
        await client.ApplyActionAsync(profile, "Stop", "session-1");

        Assert.Contains("\"brightness\":40", Assert.Single(puts).Body);
    }

    private static HueClient CreateBridgeClient(Func<int> getBrightness, List<(string Path, string Body)> puts)
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            var json = "{\"data\":[]}";
            if (req.Method == HttpMethod.Put)
            {
                puts.Add((path, req.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
            }
            else if (path.EndsWith("/room", StringComparison.Ordinal))
            {
                json = "{\"data\":[{\"id\":\"room-1\",\"services\":[{\"rid\":\"grouped-room\",\"rtype\":\"grouped_light\"}],\"children\":[{\"rid\":\"device-1\",\"rtype\":\"device\"}]}]}";
            }
            else if (path.EndsWith("/zone", StringComparison.Ordinal))
            {
                json = "{\"data\":[{\"id\":\"zone-1\",\"services\":[{\"rid\":\"grouped-zone\",\"rtype\":\"grouped_light\"}],\"children\":[{\"rid\":\"light-2\",\"rtype\":\"light\"}]}]}";
            }
            else if (path.EndsWith("/scene", StringComparison.Ordinal))
            {
                json = "{\"data\":[{\"id\":\"scene-1\",\"actions\":[{\"target\":{\"rid\":\"light-3\",\"rtype\":\"light\"},\"action\":{\"on\":{\"on\":true}}}]}]}";
            }
            else if (path.EndsWith("/light", StringComparison.Ordinal))
            {
                var lights = Enumerable.Range(1, 3).Select(i =>
                    $"{{\"id\":\"light-{i}\",\"owner\":{{\"rid\":\"device-{i}\",\"rtype\":\"device\"}},\"on\":{{\"on\":true}},\"dimming\":{{\"brightness\":{getBrightness()}}}}}");
                json = "{\"data\":[" + string.Join(",", lights) + "]}";
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json),
            };
        });

        PluginTestHelper.CreateMockPlugin(new PluginConfiguration
        {
            BridgeIp = "192.168.1.100",
            BridgeUsername = "valid-user",
        });

        return new HueClient(new HttpClient(handler), NullLogger<HueClient>.Instance);
    }
}

internal static class HeaderTestExtensions
{
    public static string? AsContract(this System.Collections.Generic.IEnumerable<string> values)
    {
        using var enumerator = values.GetEnumerator();
        return enumerator.MoveNext() ? enumerator.Current : null;
    }
}
