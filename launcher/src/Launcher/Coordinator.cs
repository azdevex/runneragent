using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace RunnerAgent;

/// <summary>Calls the coordinator with a fresh GitHub Actions OIDC token each time.</summary>
public class Coordinator(HttpClient http, string baseUrl, string jobId)
{
    async Task<string> OidcAsync()
    {
        var url = Environment.GetEnvironmentVariable("ACTIONS_ID_TOKEN_REQUEST_URL") ?? throw new InvalidOperationException("no OIDC request url");
        var tok = Environment.GetEnvironmentVariable("ACTIONS_ID_TOKEN_REQUEST_TOKEN") ?? "";
        using var req = new HttpRequestMessage(HttpMethod.Get, url + "&audience=runneragent");
        req.Headers.Authorization = new("Bearer", tok);
        using var res = await http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var jwt = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["value"]!.GetValue<string>();
        Console.WriteLine("::add-mask::" + jwt);
        return jwt;
    }

    public async Task<JsonNode?> PostAsync(string what, JsonNode? body = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/runner/{jobId}/{what}");
        req.Headers.Authorization = new("Bearer", await OidcAsync());
        req.Content = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"coordinator {what}: HTTP {(int)res.StatusCode}");
        return JsonNode.Parse(text);
    }
}
