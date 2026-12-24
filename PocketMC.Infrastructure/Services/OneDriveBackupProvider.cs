using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class OneDriveBackupProvider : ICloudBackupProvider
    {
        public const string ClientId = "b6d4713b-afdf-4e6e-bf14-08aa6633d6c9";
        private readonly string[] Scopes = new[] { "Files.ReadWrite.AppFolder", "offline_access", "User.Read" };

        public CloudBackupProviderType ProviderType => CloudBackupProviderType.OneDrive;

        private readonly ISettingsService _settingsService;
        private readonly ILogger<OneDriveBackupProvider> _logger;
        private readonly HttpClient _httpClient;
        private IPublicClientApplication? _pca;

        public OneDriveBackupProvider(ISettingsService settingsService, ILogger<OneDriveBackupProvider> logger, HttpClient httpClient)
        {
            _settingsService = settingsService;
            _logger = logger;
            _httpClient = httpClient;
        }

        private IPublicClientApplication GetPca()
        {
            if (_pca == null)
            {
                _pca = PublicClientApplicationBuilder.Create(ClientId)
                    .WithRedirectUri("http://localhost")
                    .Build();

                _pca.UserTokenCache.SetBeforeAccess(args =>
                {
                    var settings = _settingsService.Settings;
                    if (settings.CloudTokens.TryGetValue("OneDrive", out var tokens) && !string.IsNullOrEmpty(tokens.RefreshToken))
                    {
                        try { args.TokenCache.DeserializeMsalV3(Convert.FromBase64String(tokens.RefreshToken)); }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to deserialize OneDrive token cache.");
                        }
                    }
                });

                _pca.UserTokenCache.SetAfterAccess(args =>
                {
                    if (args.HasStateChanged)
                    {
                        byte[] cacheBytes = args.TokenCache.SerializeMsalV3();
                        var settings = _settingsService.Settings;
                        if (!settings.CloudTokens.ContainsKey("OneDrive"))
                            settings.CloudTokens["OneDrive"] = new CloudOAuthTokenSet { Provider = CloudBackupProviderType.OneDrive };

                        settings.CloudTokens["OneDrive"].RefreshToken = Convert.ToBase64String(cacheBytes);
                        _settingsService.Save();
                    }
                });
            }
            return _pca;
        }

        // Never use cache enumeration order for uploads: more than one Microsoft
        // account may be present after switching accounts or merging a profile.
        public static IAccount? SelectConnectedAccount(IEnumerable<IAccount> accounts, string? selectedId)
        {
            if (string.IsNullOrWhiteSpace(selectedId)) return null;
            var matches = accounts.Where(account => string.Equals(account.HomeAccountId?.Identifier,
                selectedId, StringComparison.Ordinal)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private IAccount? GetSelectedAccount(IEnumerable<IAccount> accounts) =>
            _settingsService.Settings.CloudTokens.TryGetValue("OneDrive", out var tokens)
                ? SelectConnectedAccount(accounts, tokens.AccountId) : null;

        private async Task<string?> GetValidAccessTokenAsync(CancellationToken ct)
        {
            var pca = GetPca();
            var accounts = await pca.GetAccountsAsync();
            var selectedAccount = GetSelectedAccount(accounts);

            if (selectedAccount != null)
            {
                try
                {
                    var result = await pca.AcquireTokenSilent(Scopes, selectedAccount).ExecuteAsync(ct);
                    return result.AccessToken;
                }
                catch (MsalUiRequiredException)
                {
                    return null;
                }
            }
            return null;
        }

        public async Task<CloudBackupConnectionStatus> GetStatusAsync(CancellationToken ct)
        {
            var settings = _settingsService.Settings;
            if (!settings.CloudTokens.ContainsKey("OneDrive")) return CloudBackupConnectionStatus.Disconnected;

            string? token = await GetValidAccessTokenAsync(ct);
            return token != null ? CloudBackupConnectionStatus.Connected : CloudBackupConnectionStatus.Expired;
        }

        public async Task<CloudBackupAccount?> GetAccountAsync(CancellationToken ct)
        {
            var pca = GetPca();
            var accounts = await pca.GetAccountsAsync();
            var acc = GetSelectedAccount(accounts);
            if (acc == null) return null;

            var status = await GetStatusAsync(ct);
            return new CloudBackupAccount
            {
                Provider = ProviderType,
                DisplayName = acc.Username,
                Email = acc.Username,
                Status = status
            };
        }

        public async Task ConnectAsync(CancellationToken ct)
        {
            var pca = GetPca();
            var result = await pca.AcquireTokenInteractive(Scopes)
                .WithPrompt(Prompt.SelectAccount)
                .WithUseEmbeddedWebView(false)
                .ExecuteAsync(ct);

            var settings = _settingsService.Settings;
            if (!settings.CloudTokens.ContainsKey("OneDrive"))
                settings.CloudTokens["OneDrive"] = new CloudOAuthTokenSet { Provider = ProviderType };

            settings.CloudTokens["OneDrive"].AccessToken = result.AccessToken;
            settings.CloudTokens["OneDrive"].AccountId = result.Account.HomeAccountId.Identifier;
            settings.CloudTokens["OneDrive"].ConnectionId = Guid.NewGuid();
            settings.CloudTokens["OneDrive"].ExpiresAtUtc = result.ExpiresOn;
            _settingsService.Save();
        }

        public async Task DisconnectAsync(CancellationToken ct)
        {
            var pca = GetPca();
            var accounts = await pca.GetAccountsAsync();
            foreach (var acc in accounts)
            {
                await pca.RemoveAsync(acc);
            }

            var settings = _settingsService.Settings;
            settings.CloudTokens.Remove("OneDrive");
            _settingsService.Save();
        }

        public Task ValidateAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task<CloudBackupUploadResult> UploadBackupAsync(CloudBackupUploadRequest request)
        {
            return await Providers.ResilientUploadPolicy.ExecuteAsync(async (cancellationToken) =>
            {
                string? token = await GetValidAccessTokenAsync(cancellationToken);
                if (token == null) throw new UnauthorizedAccessException("OneDrive token expired or missing.");

                string sanitizedInstance = CloudPathSanitizer.SanitizeFolderName(request.InstanceName);
                string safeName = CloudPathSanitizer.SanitizeFolderName(request.BackupFileName);
                string remotePath = $"/{sanitizedInstance}-{request.InstanceId}/{safeName}";

                var itemPath = Uri.EscapeDataString($"{sanitizedInstance}-{request.InstanceId}") + "/" + Uri.EscapeDataString(safeName);
                var createSessionUrl = $"https://graph.microsoft.com/v1.0/me/drive/special/approot:/{itemPath}:/createUploadSession";

                using var requestMsg = new HttpRequestMessage(HttpMethod.Post, createSessionUrl);
                requestMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                requestMsg.Content = new StringContent("{\"item\": {\"@microsoft.graph.conflictBehavior\": \"replace\"}}", Encoding.UTF8, "application/json");

                using var response = await _httpClient.SendAsync(requestMsg, cancellationToken);
                response.EnsureSuccessStatusCode();

                var sessionJson = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(sessionJson);
                var uploadUrl = doc.RootElement.GetProperty("uploadUrl").GetString()!;
                if (!Uri.TryCreate(uploadUrl, UriKind.Absolute, out var uploadTarget) || uploadTarget.Scheme != "https" || !string.IsNullOrEmpty(uploadTarget.UserInfo))
                    throw new IOException("OneDrive did not supply a secure upload session.");

                var fileInfo = new FileInfo(request.LocalZipPath);
                long totalBytes = fileInfo.Length;

                int chunkSize = 320 * 1024 * 10;

                using var fileStream = File.OpenRead(request.LocalZipPath);
                byte[] buffer = new byte[chunkSize];
                long bytesUploaded = 0;
                string? uploadedFileId = null;

                while (bytesUploaded < totalBytes)
                {
                    int bytesRead = await fileStream.ReadAsync(buffer, 0, chunkSize, cancellationToken);
                    if (bytesRead == 0) break;

                    long endRange = bytesUploaded + bytesRead - 1;
                    var chunkContent = new ByteArrayContent(buffer, 0, bytesRead);
                    chunkContent.Headers.ContentRange = new ContentRangeHeaderValue(bytesUploaded, endRange, totalBytes);

                    using var chunkMsg = new HttpRequestMessage(HttpMethod.Put, uploadTarget);
                    chunkMsg.Content = chunkContent;

                    using var chunkResponse = await _httpClient.SendAsync(chunkMsg, cancellationToken);
                    chunkResponse.EnsureSuccessStatusCode();
                    if (endRange == totalBytes - 1)
                        uploadedFileId = await ReadCompletedItemIdAsync(chunkResponse, totalBytes, cancellationToken);
                    else if (chunkResponse.StatusCode != System.Net.HttpStatusCode.Accepted)
                        throw new IOException("OneDrive returned an unexpected intermediate upload response.");

                    bytesUploaded += bytesRead;
                    request.Progress?.Report(new CloudBackupProgress
                    {
                        Provider = ProviderType,
                        Stage = "Uploading",
                        BytesUploaded = bytesUploaded,
                        TotalBytes = totalBytes,
                        Percent = (double)bytesUploaded / totalBytes * 100,
                        Message = "Uploading chunks..."
                    });
                }

                if (bytesUploaded != totalBytes || string.IsNullOrWhiteSpace(uploadedFileId))
                    throw new IOException("OneDrive did not confirm the entire backup.");

                return new CloudBackupUploadResult
                {
                    Success = true,
                    Provider = ProviderType,
                    ProviderFileId = uploadedFileId,
                    RemotePath = remotePath,
                    BytesUploaded = bytesUploaded,
                    Recoverable = false
                };
            }, _logger, request.CancellationToken);
        }

        public static async Task<string> ReadCompletedItemIdAsync(HttpResponseMessage response, long expectedBytes, CancellationToken ct)
        {
            if (response.StatusCode is not (System.Net.HttpStatusCode.Created or System.Net.HttpStatusCode.OK))
                throw new IOException("OneDrive has not completed the upload.");
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var item = result.RootElement;
            if (!item.TryGetProperty("id", out var id) || string.IsNullOrWhiteSpace(id.GetString()) ||
                !item.TryGetProperty("size", out var size) || !size.TryGetInt64(out var bytes) || bytes != expectedBytes)
                throw new IOException("OneDrive did not confirm the uploaded item and size.");
            return id.GetString()!;
        }

        public async Task<IReadOnlyList<CloudRemoteBackupItem>> ListBackupsAsync(Guid instanceId, string instanceName, CancellationToken ct)
        {
            string sanitizedInstance = CloudPathSanitizer.SanitizeFolderName(instanceName);
            string folderPath = $"/{sanitizedInstance}-{instanceId}";
            string url = $"https://graph.microsoft.com/v1.0/me/drive/special/approot:/{Uri.EscapeDataString(folderPath.TrimStart('/'))}:/children";

            string? token = await GetValidAccessTokenAsync(ct);
            if (token == null) return Array.Empty<CloudRemoteBackupItem>();

            return await CloudBackupPages.LoadAsync(async (cursor, ctPage) =>
            {
                // Continuation URLs are data, not authority to forward this account's bearer token.
                using var req = new HttpRequestMessage(HttpMethod.Get, CloudBackupPages.GraphPageUri(cursor ?? url));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _httpClient.SendAsync(req, ctPage);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound && cursor == null)
                    return (new List<CloudRemoteBackupItem>(), (string?)null);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ctPage));
                var entries = new List<CloudRemoteBackupItem>();
                foreach (var item in doc.RootElement.GetProperty("value").EnumerateArray())
                {
                    if (!item.TryGetProperty("file", out _)) continue;
                    var name = item.GetProperty("name").GetString()!;
                    entries.Add(new CloudRemoteBackupItem { Provider = ProviderType, ProviderFileId = item.GetProperty("id").GetString()!,
                        FileName = name, RemotePath = folderPath + "/" + name, SizeBytes = item.GetProperty("size").GetInt64(),
                        CreatedUtc = item.GetProperty("createdDateTime").GetDateTimeOffset() });
                }
                return (entries, doc.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null);
            }, ct);
        }

        public async Task DeleteBackupAsync(string providerFileId, CancellationToken ct)
        {
            string? token = await GetValidAccessTokenAsync(ct);
            if (token == null) throw new UnauthorizedAccessException("Reconnect OneDrive before deleting a backup.");

            var url = $"https://graph.microsoft.com/v1.0/me/drive/items/{Uri.EscapeDataString(providerFileId)}";
            using var requestMsg = new HttpRequestMessage(HttpMethod.Delete, url);
            requestMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await _httpClient.SendAsync(requestMsg, ct);
            response.EnsureSuccessStatusCode();
        }

        public async Task DownloadBackupAsync(string providerFileId, string localDestinationPath, CancellationToken ct, IProgress<double>? progress = null)
        {
            string? token = await GetValidAccessTokenAsync(ct);
            if (token == null) throw new UnauthorizedAccessException("OneDrive token is expired or missing.");

            var url = $"https://graph.microsoft.com/v1.0/me/drive/items/{Uri.EscapeDataString(providerFileId)}/content";
            using var requestMsg = new HttpRequestMessage(HttpMethod.Get, url);
            requestMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await _httpClient.SendAsync(requestMsg, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            long totalSize = response.Content.Headers.ContentLength ?? 0;

            using var stream = new FileStream(localDestinationPath, FileMode.Create, FileAccess.Write);
            using var downloadStream = await response.Content.ReadAsStreamAsync(ct);
            
            var buffer = new byte[81920];
            int bytesRead;
            long totalRead = 0;
            
            while ((bytesRead = await downloadStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                await stream.WriteAsync(buffer, 0, bytesRead, ct);
                totalRead += bytesRead;
                if (totalSize > 0 && progress != null)
                {
                    progress.Report((double)totalRead / totalSize * 100.0);
                }
            }
        }
    }
}
