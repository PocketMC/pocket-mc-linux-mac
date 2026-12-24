using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using PocketMC.RemoteControl.Hosting;
using PocketMC.RemoteControl.Models;
using PocketMC.RemoteControl.Services;
using PocketMC.RemoteControl.Tunnels;
using Xunit;

namespace PocketMC.Tests;

public class RemoteDashboardHostTests
{
    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task ScopedOperatorUsesOnlyAssignedInstancesAndPermissionsAndCanLogOut()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var root = Directory.CreateTempSubdirectory().FullName;
        var settings = new SettingsService(root);
        var remote = settings.Settings.RemoteControl;
        remote.Enabled = true;
        remote.RequireAuthentication = true;
        remote.Port = GetFreePort();
        remote.Username = "Owner";
        var auth = new RemoteAuthenticationService();
        remote.PasswordHash = auth.HashPassword("fixture-owner");
        var assigned = new ServerInstance { Id = Guid.NewGuid(), Name = "Assigned", Slug = "assigned", Path = root };
        var other = new ServerInstance { Id = Guid.NewGuid(), Name = "Other", Slug = "other", Path = root };
        var operatorUser = new RemoteControlUser { Username = "Builder", PasswordHash = auth.HashPassword("fixture-builder"),
            AllowAllInstances = false, AllowRemoteServerSettings = true, AllowedInstanceIds = new() { assigned.Id } };
        remote.Users.Add(operatorUser);
        var instances = new FakeInstanceService();
        instances.Instances.Add(assigned);
        instances.Instances.Add(other);
        var processes = new FakeProcessRunner();
        var network = new LocalNetworkAddressService();
        var audit = new RemoteAuditLogService(root);
        var logs = new FakeConsoleLogService();
        var host = new RemoteDashboardHost(settings, instances, processes, auth, audit, new RemoteRequestLimiter(),
            new RemoteConsoleWebSocketHandler(logs), new RemoteTunnelManager(Array.Empty<IRemoteTunnelProvider>()),
            network, new RemoteStatusService(instances, processes, new FakePlayerService(), new ProcessMetricsTracker(), network),
            new RemoteInstanceControlService(instances, new RecordingRemoteLifecycle()),
            new RemotePlayerActionService(instances, processes, audit));
        try
        {
            await host.StartAsync(timeout.Token);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{remote.Port}") };
            async Task<HttpResponseMessage> SignIn() => await client.PostAsync("/api/login", new StringContent(
                JsonSerializer.Serialize(new { username = "Builder", password = "fixture-builder" }), Encoding.UTF8, "application/json"), timeout.Token);
            using var login = await SignIn();
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var list = await client.GetAsync("/api/instances", timeout.Token);
            list.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await list.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(1, document.RootElement.GetArrayLength());
            Assert.Equal(assigned.Id, document.RootElement[0].GetProperty("id").GetGuid());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/instances/{other.Id}/status", timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/instances/{assigned.Id}/properties", timeout.Token)).StatusCode);
            string notePath=$"/api/instances/{assigned.Id}/notes/setup.txt";
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync($"/api/instances/{assigned.Id}/notes",timeout.Token)).StatusCode);
            operatorUser.AllowRemoteFileManager=true;
            using var noteBody=new StringContent("{\"content\":\"Gather wood at spawn.\"}",Encoding.UTF8,"application/json");
            Assert.Equal(HttpStatusCode.OK,(await client.PutAsync(notePath,noteBody,timeout.Token)).StatusCode);
            using var note=await client.GetAsync(notePath,timeout.Token);
            Assert.Contains("Gather wood",await note.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync($"/api/instances/{other.Id}/notes",timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync($"/api/instances/{assigned.Id}/files",timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK,(await client.DeleteAsync(notePath,timeout.Token)).StatusCode);
            operatorUser.AllowRemoteFileManager=false;
            Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(notePath,timeout.Token)).StatusCode);
            operatorUser.AllowRemoteServerSettings = false;
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/instances/{assigned.Id}/properties", timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/logout", null, timeout.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/instances", timeout.Token)).StatusCode);
            using var again = await SignIn();
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            remote.Users.Clear();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/instances", timeout.Token)).StatusCode);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RemoteDashboardHost_StartsAndServesRestEndpoints()
    {
        int port = GetFreePort();
        string tempDir = Path.Combine(Path.GetTempPath(), "pocketmc_remote_test_" + Guid.NewGuid());
        Directory.CreateDirectory(tempDir);

        try
        {
            var settingsService = new SettingsService(tempDir);
            settingsService.Settings.RemoteControl.Enabled = true;
            settingsService.Settings.RemoteControl.Port = port;
            settingsService.Settings.RemoteControl.RequireAuthentication = false; // Disable auth for testing public API contracts

            var fakeInstService = new FakeInstanceService();
            var instDir = Path.Combine(tempDir, "instances", "survival-1");
            Directory.CreateDirectory(instDir);
            File.WriteAllText(Path.Combine(instDir, "server.properties"), "motd=Test Server\nmax-players=25\n");
            File.WriteAllText(Path.Combine(instDir, "eula.txt"), "eula=true\n");

            var inst = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "Survival Server",
                Slug = "survival-1",
                Path = instDir,
                EngineType = EngineType.Paper,
                EngineVersion = "1.20.4"
            };
            fakeInstService.Instances.Add(inst);

            var fakeProcessRunner = new FakeProcessRunner();
            var fakePlayerService = new FakePlayerService();
            var metricsTracker = new ProcessMetricsTracker();
            var localNet = new LocalNetworkAddressService();
            var authService = new RemoteAuthenticationService();
            settingsService.Settings.RemoteControl.Username = "owner";
            settingsService.Settings.RemoteControl.PasswordHash = authService.HashPassword("contract-fixture");
            var auditLog = new RemoteAuditLogService(Path.Combine(tempDir, "logs"));
            var limiter = new RemoteRequestLimiter();
            var fakeLogService = new FakeConsoleLogService();
            var wsHandler = new RemoteConsoleWebSocketHandler(fakeLogService);
            var tunnelManager = new RemoteTunnelManager(Array.Empty<IRemoteTunnelProvider>());

            var statusService = new RemoteStatusService(fakeInstService, fakeProcessRunner, fakePlayerService, metricsTracker, localNet);
            var controlService = new RemoteInstanceControlService(fakeInstService, new RecordingRemoteLifecycle());
            var playerActionService = new RemotePlayerActionService(fakeInstService, fakeProcessRunner, auditLog);

            var host = new RemoteDashboardHost(
                settingsService,
                fakeInstService,
                fakeProcessRunner,
                authService,
                auditLog,
                limiter,
                wsHandler,
                tunnelManager,
                localNet,
                statusService,
                controlService,
                playerActionService,
                fakeLogService,
                null);

            await host.StartAsync(CancellationToken.None);
            Assert.True(host.IsRunning);

            using var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. /health
            var healthRes = await httpClient.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);

            // 2. /api/status
            var statusRes = await httpClient.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.OK, statusRes.StatusCode);
            var statusJson = await statusRes.Content.ReadAsStringAsync();
            var dashStatus = JsonSerializer.Deserialize<RemoteDashboardStatus>(statusJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(dashStatus);
            Assert.True(dashStatus.Enabled);
            Assert.True(dashStatus.HostRunning);

            // 3. /api/instances
            var instsRes = await httpClient.GetAsync("/api/instances");
            Assert.Equal(HttpStatusCode.OK, instsRes.StatusCode);
            var instsJson = await instsRes.Content.ReadAsStringAsync();
            var insts = JsonSerializer.Deserialize<RemoteInstanceDto[]>(instsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(insts);
            Assert.Single(insts);
            Assert.Equal("Survival Server", insts[0].Name);

            // 4. /api/instances/{id}/status
            var singleStatusRes = await httpClient.GetAsync($"/api/instances/{inst.Id}/status");
            Assert.Equal(HttpStatusCode.OK, singleStatusRes.StatusCode);
            var singleStatusJson = await singleStatusRes.Content.ReadAsStringAsync();
            var singleStatus = JsonSerializer.Deserialize<RemoteInstanceStatusDto>(singleStatusJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(singleStatus);
            Assert.Equal("Survival Server", singleStatus.Name);

            // 5. /api/instances/{id}/properties (GET & PUT)
            var propsRes = await httpClient.GetAsync($"/api/instances/{inst.Id}/properties");
            Assert.Equal(HttpStatusCode.OK, propsRes.StatusCode);
            var propsJson = await propsRes.Content.ReadAsStringAsync();
            var propsDto = JsonSerializer.Deserialize<RemoteServerPropertiesDto>(propsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(propsDto);
            Assert.Equal("Test Server", propsDto.Motd);
            Assert.Equal(25, propsDto.MaxPlayers);

            propsDto.Motd = "Updated Remotely";
            var putPropsRes = await httpClient.PutAsync($"/api/instances/{inst.Id}/properties",
                new StringContent(JsonSerializer.Serialize(propsDto), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, putPropsRes.StatusCode);

            // Verify properties persisted
            var reloadedProps = ServerPropertiesHelper.Load(inst.Path);
            Assert.Equal("Updated Remotely", reloadedProps.Motd);

            // LAN visitors can see the basic dashboard without a login; changing files still requires the owner.
            Assert.Equal(HttpStatusCode.Forbidden, (await httpClient.GetAsync($"/api/instances/{inst.Id}/files")).StatusCode);
            using var ownerLogin = await httpClient.PostAsync("/api/login",
                new StringContent(JsonSerializer.Serialize(new { username = "owner", password = "contract-fixture" }), Encoding.UTF8, "application/json"));
            ownerLogin.EnsureSuccessStatusCode();

            // 6. /api/instances/{id}/files
            var filesRes = await httpClient.GetAsync($"/api/instances/{inst.Id}/files");
            Assert.Equal(HttpStatusCode.OK, filesRes.StatusCode);
            var filesJson = await filesRes.Content.ReadAsStringAsync();
            var files = JsonSerializer.Deserialize<RemoteFileItemDto[]>(filesJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(files);
            Assert.Contains(files, f => f.Name == "eula.txt");

            // 7. /api/instances/{id}/files/content
            var fileContentRes = await httpClient.GetAsync($"/api/instances/{inst.Id}/files/content?path=eula.txt");
            Assert.Equal(HttpStatusCode.OK, fileContentRes.StatusCode);
            var fileContentJson = await fileContentRes.Content.ReadAsStringAsync();
            var fileContent = JsonSerializer.Deserialize<RemoteFileContentDto>(fileContentJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(fileContent);
            Assert.Equal("eula=true\n", fileContent.Content);

            // 8. Put file content
            var saveFileReq = new SaveRemoteFileContentRequest
            {
                RelativePath = "eula.txt",
                Content = "eula=false\n"
            };
            var putFileRes = await httpClient.PutAsync($"/api/instances/{inst.Id}/files/content",
                new StringContent(JsonSerializer.Serialize(saveFileReq), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, putFileRes.StatusCode);
            Assert.Equal("eula=false\n", File.ReadAllText(Path.Combine(inst.Path, "eula.txt")));

            var upload = Guid.NewGuid().ToString("N");
            async Task<HttpResponseMessage> Chunk(int index, int total, string body)
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(""), "path");
                form.Add(new StringContent("sample.txt"), "fileName");
                form.Add(new StringContent(upload), "uploadId");
                form.Add(new StringContent(index.ToString()), "chunkIndex");
                form.Add(new StringContent(total.ToString()), "totalChunks");
                form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(body)), "chunk", "sample.txt");
                return await httpClient.PostAsync($"/api/instances/{inst.Id}/files/upload/chunk", form);
            }
            var destination = Path.Combine(instDir, "sample.txt");
            await File.WriteAllTextAsync(destination, "original");
            using (var started = await Chunk(0, 2, "hello ")) Assert.Equal(HttpStatusCode.OK, started.StatusCode);
            Assert.Equal("original", await File.ReadAllTextAsync(destination));
            using (var wrongSequence = await Chunk(1, 3, "ignored")) Assert.Equal(HttpStatusCode.Conflict, wrongSequence.StatusCode);
            using (var completed = await Chunk(1, 2, "world")) Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
            Assert.Equal("hello world", await File.ReadAllTextAsync(destination));

            // Stop host
            await host.StopAsync(CancellationToken.None);
            Assert.False(host.IsRunning);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
