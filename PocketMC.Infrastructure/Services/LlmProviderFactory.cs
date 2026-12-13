using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class LlmProviderFactory
    {
        private readonly HttpClient _httpClient;
        private readonly ISecretStore _secretStore;

        public LlmProviderFactory(HttpClient httpClient, ISecretStore secretStore)
        {
            _httpClient = httpClient;
            _secretStore = secretStore;
        }

        public async Task<bool> IsOllamaRunningAsync()
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                var response = await _httpClient.GetAsync("http://localhost:11434/api/tags", cts.Token);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public async Task<List<LlmProvider>> GetAvailableProvidersAsync()
        {
            var list = new List<LlmProvider>
            {
                LlmProvider.OpenAi,
                LlmProvider.Gemini,
                LlmProvider.Claude,
                LlmProvider.Groq,
                LlmProvider.OpenRouter,
                LlmProvider.Mistral,
                LlmProvider.Grok
            };

            if (await IsOllamaRunningAsync())
            {
                list.Add(LlmProvider.Ollama);
            }

            return list;
        }

        public Task<DiagnosticResult> SendRequestAsync(
            LlmProvider provider,
            string systemPrompt,
            string userPrompt,
            string? customApiKey = null,
            string? customModelName = null)
        {
            return SendRequestInternalAsync(
                provider,
                systemPrompt,
                userPrompt,
                customApiKey,
                customModelName,
                customEndpoint: null,
                useCloudBearerAuth: false,
                CancellationToken.None);
        }

        public async Task<DiagnosticResult> SendConfiguredRequestAsync(
            Settings settings,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(settings);

            string providerName = settings.AiProvider ?? "Gemini";
            string? key = settings.GetCurrentAiKey();
            string? model = settings.GetCurrentAiModel();
            string? endpoint = settings.GetCurrentAiEndpoint();

            if (string.Equals(providerName, "OpenAI-Compatible", StringComparison.OrdinalIgnoreCase))
            {
                return await SendOpenAiCompatibleAsync(endpoint, key, model, systemPrompt, userPrompt, cancellationToken)
                    .ConfigureAwait(false);
            }

            bool isOllama = string.Equals(providerName, "Ollama", StringComparison.OrdinalIgnoreCase);
            bool isOllamaCloud = isOllama && string.Equals(settings.OllamaMode, "Cloud", StringComparison.OrdinalIgnoreCase);
            LlmProvider mapped = ParseProviderName(providerName);

            return await SendRequestInternalAsync(
                mapped,
                systemPrompt,
                userPrompt,
                key,
                model,
                endpoint,
                isOllamaCloud,
                cancellationToken).ConfigureAwait(false);
        }

        public static LlmProvider ParseProviderName(string? providerName)
        {
            return (providerName ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "openai" => LlmProvider.OpenAi,
                "anthropic" or "claude" => LlmProvider.Claude,
                "ollama" => LlmProvider.Ollama,
                "groq" => LlmProvider.Groq,
                "openrouter" => LlmProvider.OpenRouter,
                "mistral" => LlmProvider.Mistral,
                "grok" => LlmProvider.Grok,
                _ => LlmProvider.Gemini
            };
        }

        private async Task<DiagnosticResult> SendOpenAiCompatibleAsync(
            string? endpoint,
            string? apiKey,
            string? model,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return new DiagnosticResult
                {
                    Success = false,
                    Content = string.Empty,
                    ErrorMessage = "OpenAI-Compatible endpoint URL is not configured in App Settings."
                };
            }

            try
            {
                string trimmed = endpoint.Trim().TrimEnd('/');
                string requestUrl = trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? trimmed
                    : $"{trimmed}/v1/chat/completions";

                using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    request.Headers.Add("Authorization", $"Bearer {apiKey}");
                }

                var payload = new
                {
                    model = string.IsNullOrWhiteSpace(model) ? "gpt-6-luna" : model,
                    messages = new[]
                    {
                        new { role = "system", content = systemPrompt },
                        new { role = "user", content = userPrompt }
                    }
                };
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                string responseString = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new DiagnosticResult
                    {
                        Success = false,
                        Content = string.Empty,
                        ErrorMessage = $"LLM Provider returned error ({response.StatusCode}): {responseString}"
                    };
                }

                using var doc = JsonDocument.Parse(responseString);
                string text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
                return new DiagnosticResult { Success = true, Content = text };
            }
            catch (Exception ex)
            {
                return new DiagnosticResult
                {
                    Success = false,
                    Content = string.Empty,
                    ErrorMessage = $"Failed to execute AI request: {ex.Message}"
                };
            }
        }

        private async Task<DiagnosticResult> SendRequestInternalAsync(
            LlmProvider provider,
            string systemPrompt,
            string userPrompt,
            string? customApiKey,
            string? customModelName,
            string? customEndpoint,
            bool useCloudBearerAuth,
            CancellationToken cancellationToken)
        {
            // 1. Resolve API key if needed
            string? apiKey = customApiKey;
            if (string.IsNullOrEmpty(apiKey) && provider != LlmProvider.Ollama)
            {
                var secretKeyName = provider switch
                {
                    LlmProvider.OpenAi => "openai_api_key",
                    LlmProvider.Gemini => "gemini_api_key",
                    LlmProvider.Claude => "claude_api_key",
                    LlmProvider.Groq => "groq_api_key",
                    LlmProvider.OpenRouter => "openrouter_api_key",
                    LlmProvider.Mistral => "mistral_api_key",
                    LlmProvider.Grok => "grok_api_key",
                    _ => throw new ArgumentOutOfRangeException()
                };
                apiKey = await _secretStore.GetAsync(secretKeyName);
            }

            if (string.IsNullOrEmpty(apiKey) && provider != LlmProvider.Ollama)
            {
                return new DiagnosticResult
                {
                    Success = false,
                    Content = string.Empty,
                    ErrorMessage = $"API key for {provider} is not configured. Please configure it in Server Settings or supply a custom key."
                };
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "");
                string jsonPayload = "";

                switch (provider)
                {
                    case LlmProvider.OpenAi:
                        {
                            var model = customModelName ?? "gpt-6-luna";
                            request.RequestUri = new Uri("https://api.openai.com/v1/chat/completions");
                            request.Headers.Add("Authorization", $"Bearer {apiKey}");

                            var payload = new
                            {
                                model = model,
                                messages = new[]
                                {
                                    new { role = "system", content = systemPrompt },
                                    new { role = "user", content = userPrompt }
                                }
                            };
                            jsonPayload = JsonSerializer.Serialize(payload);
                            break;
                        }
                    case LlmProvider.Gemini:
                        {
                            var model = customModelName ?? "gemini-3.8-flash";
                            request.RequestUri = new Uri($"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}");

                            var payload = new
                            {
                                contents = new[]
                                {
                                    new
                                    {
                                        parts = new[]
                                        {
                                            new { text = $"{systemPrompt}\n\n{userPrompt}" }
                                        }
                                    }
                                }
                            };
                            jsonPayload = JsonSerializer.Serialize(payload);
                            break;
                        }
                    case LlmProvider.Claude:
                        {
                            var model = customModelName ?? "claude-haiku-5-5";
                            request.RequestUri = new Uri("https://api.anthropic.com/v1/messages");
                            request.Headers.Add("x-api-key", apiKey);
                            request.Headers.Add("anthropic-version", "2023-06-01");

                            var payload = new
                            {
                                model = model,
                                max_tokens = 2048,
                                system = systemPrompt,
                                messages = new[]
                                {
                                    new { role = "user", content = userPrompt }
                                }
                            };
                            jsonPayload = JsonSerializer.Serialize(payload);
                            break;
                        }
                    case LlmProvider.Ollama:
                        {
                            var model = string.IsNullOrWhiteSpace(customModelName) ? "qwen3:8b" : customModelName;
                            string baseUrl = string.IsNullOrWhiteSpace(customEndpoint)
                                ? "http://localhost:11434"
                                : customEndpoint.Trim().TrimEnd('/');
                            request.RequestUri = new Uri($"{baseUrl}/api/generate");
                            if (useCloudBearerAuth && !string.IsNullOrWhiteSpace(apiKey))
                            {
                                request.Headers.Add("Authorization", $"Bearer {apiKey}");
                            }

                            var payload = new
                            {
                                model = model,
                                system = systemPrompt,
                                prompt = userPrompt,
                                stream = false
                            };
                            jsonPayload = JsonSerializer.Serialize(payload);
                            break;
                        }
                    case LlmProvider.Groq:
                    case LlmProvider.OpenRouter:
                    case LlmProvider.Mistral:
                    case LlmProvider.Grok:
                        {
                            var (url, defaultModel) = provider switch
                            {
                                LlmProvider.Groq => ("https://api.groq.com/openai/v1/chat/completions", "openai/gpt-oss-20b"),
                                LlmProvider.OpenRouter => ("https://openrouter.ai/api/v1/chat/completions", "openrouter/free"),
                                LlmProvider.Mistral => ("https://api.mistral.ai/v1/chat/completions", "mistral-large-latest"),
                                LlmProvider.Grok => ("https://api.x.ai/v1/chat/completions", "grok-4.7"),
                                _ => throw new ArgumentOutOfRangeException()
                            };

                            var model = customModelName ?? defaultModel;
                            request.RequestUri = new Uri(url);
                            request.Headers.Add("Authorization", $"Bearer {apiKey}");

                            if (provider == LlmProvider.OpenRouter)
                            {
                                request.Headers.Add("HTTP-Referer", "https://pocketmc.app");
                                request.Headers.Add("X-Title", "PocketMC");
                            }

                            var payload = new
                            {
                                model = model,
                                messages = new[]
                                {
                                    new { role = "system", content = systemPrompt },
                                    new { role = "user", content = userPrompt }
                                }
                            };
                            jsonPayload = JsonSerializer.Serialize(payload);
                            break;
                        }
                }

                request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var responseString = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return new DiagnosticResult
                    {
                        Success = false,
                        Content = string.Empty,
                        ErrorMessage = $"LLM Provider returned error ({response.StatusCode}): {responseString}"
                    };
                }

                var doc = JsonDocument.Parse(responseString);
                string responseText = provider switch
                {
                    LlmProvider.OpenAi or LlmProvider.Groq or LlmProvider.OpenRouter or LlmProvider.Mistral or LlmProvider.Grok 
                        => doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty,
                    LlmProvider.Gemini => ExtractGeminiText(doc.RootElement),
                    LlmProvider.Claude => ExtractClaudeText(doc.RootElement),
                    LlmProvider.Ollama => doc.RootElement.GetProperty("response").GetString() ?? string.Empty,
                    _ => throw new ArgumentOutOfRangeException()
                };

                return new DiagnosticResult
                {
                    Success = true,
                    Content = responseText
                };
            }
            catch (Exception ex)
            {
                return new DiagnosticResult
                {
                    Success = false,
                    Content = string.Empty,
                    ErrorMessage = $"Failed to execute AI diagnostics: {ex.Message}"
                };
            }
        }

        public async Task<List<string>> GetModelsForProviderAsync(LlmProvider provider)
        {
            try
            {
                if (provider == LlmProvider.Ollama)
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var response = await _httpClient.GetAsync("http://localhost:11434/api/tags", cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        var json = await response.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(json);
                        var modelsList = new List<string>();
                        if (doc.RootElement.TryGetProperty("models", out var modelsElement) && modelsElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var modelItem in modelsElement.EnumerateArray())
                            {
                                if (modelItem.TryGetProperty("name", out var nameElement))
                                {
                                    modelsList.Add(nameElement.GetString()!);
                                }
                            }
                        }
                        if (modelsList.Count > 0) return modelsList;
                    }
                    return new List<string> { "qwen3:8b", "gemma4:12b", "llama3.2:3b", "deepseek-r1:8b", "phi4:14b" };
                }
            }
            catch
            {
                // Fallback to defaults if Ollama is not responding
            }

            return provider switch
            {
                LlmProvider.OpenAi => new List<string> { "gpt-6.3-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna", "gpt-5.6-sol", "gpt-4o-mini" },
                LlmProvider.Gemini => new List<string> { "gemini-4-carbon", "gemini-4-neon", "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite" },
                LlmProvider.Claude => new List<string> { "claude-fable-5-2", "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-opus-4-8", "claude-sonnet-4-6", "claude-haiku-4-5-20251001" },
                LlmProvider.Groq => new List<string> { "openai/gpt-oss-20b", "openai/gpt-oss-120b", "qwen/qwen3.8-27b", "llama-3.3-70b-versatile", "llama-3.1-8b-instant", "meta-models/muse-spark-open", "minimaxai/minimax-m2.7" },
                LlmProvider.OpenRouter => new List<string> { "openrouter/free", "google/gemma-4-31b-it:free", "nvidia/nemotron-3.5-super-vl:free", "google/gemini-3.8-flash", "anthropic/claude-sonnet-5.5", "openai/gpt-6.2-sol" },
                LlmProvider.Mistral => new List<string> { "mistral-large-latest", "mistral-medium-latest", "mistral-small-latest", "ministral-14b-latest", "ministral-8b-latest", "ministral-3b-latest", "devstral-latest" },
                LlmProvider.Grok => new List<string> { "grok-4.7", "grok-4.6", "grok-4.3", "grok-4.20" },
                _ => new List<string>()
            };
        }

        private static string ExtractGeminiText(JsonElement root)
        {
            var parts = root.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts");
            string? fallback = null;
            foreach (var part in parts.EnumerateArray())
            {
                if (!part.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
                    continue;

                var text = textProp.GetString();
                if (text is null)
                    continue;

                fallback ??= text;
                if (!part.TryGetProperty("thought", out var thoughtProp) || thoughtProp.ValueKind != JsonValueKind.True)
                    return text;
            }
            return fallback ?? string.Empty;
        }

        private static string ExtractClaudeText(JsonElement root)
        {
            var content = root.GetProperty("content");
            string? fallback = null;
            foreach (var block in content.EnumerateArray())
            {
                if (!block.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
                    continue;

                var text = textProp.GetString();
                if (text is null)
                    continue;

                fallback ??= text;
                if (!block.TryGetProperty("type", out var typeProp) || string.Equals(typeProp.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                    return text;
            }
            return fallback ?? string.Empty;
        }
    }
}
