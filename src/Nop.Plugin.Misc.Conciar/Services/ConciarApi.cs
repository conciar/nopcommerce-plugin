using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Nop.Core.Caching;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>Conciar's API for nopCommerce shops (nopcommerce/v1).</summary>
public class ConciarApi(HttpClient http, StateStore state, ILocker locker)
{
    /// <summary>Set while the merchant has to do something: "reconnect" or "subscription".</summary>
    public const string PROBLEM = "problem";

    private const string TOKENS = "tokens";

    public record Tokens(string ClientId, string Access, string Refresh, DateTime ExpiresUtc);

    public static string Url { get; } = (Environment.GetEnvironmentVariable(ConciarDefaults.API_URL_VARIABLE) is { Length: > 0 } url ? url : ConciarDefaults.API_URL).TrimEnd('/');

    public Task<JsonElement> GetAsync(string path, int seconds = 20) => CallAsync(HttpMethod.Get, path, null, seconds);

    public Task<JsonElement> PostAsync(string path, object body, int seconds = 30) => CallAsync(HttpMethod.Post, path, body, seconds);

    /// <summary>A file with its fields, as a form.</summary>
    public Task<JsonElement> UploadAsync(string path, Dictionary<string, string> fields, byte[] file, string type) =>
        CallAsync(HttpMethod.Post, path, new Upload(fields, file, type), 60);

    private record Upload(Dictionary<string, string> Fields, byte[] File, string Type)
    {
        /// <summary>New for every attempt: content can be sent once.</summary>
        public HttpContent Content()
        {
            var form = new MultipartFormDataContent();
            foreach (var (name, value) in Fields)
                form.Add(new StringContent(value), name);
            var content = new ByteArrayContent(File);
            content.Headers.ContentType = new MediaTypeHeaderValue(Type);
            form.Add(content, "file", "picture." + Type.Split('/')[1]);

            return form;
        }
    }

    public Task<JsonElement> DeleteAsync(string path) => CallAsync(HttpMethod.Delete, path, null, 15);

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, object body, int seconds)
    {
        JsonElement answer;
        try
        {
            var token = await TokenAsync(seconds);
            try
            {
                answer = await RequestAsync(method, "/nopcommerce/v1/" + path, body, seconds, token);
            }
            catch (ConciarException e) when (e.Status == 401)
            {
                // Another request may have renewed the token in between: read it again, once.
                answer = await RequestAsync(method, "/nopcommerce/v1/" + path, body, seconds, await TokenAsync(seconds, token));
            }
        }
        catch (ConciarException e) when (e.Status is 401 or 402)
        {
            await ProblemAsync(e.Status == 401 ? "reconnect" : "subscription");
            throw;
        }

        if (await state.GetAsync<string>(PROBLEM) is not null)
            await state.ForgetAsync(PROBLEM);

        return answer;
    }

    /// <summary>Any request to Conciar.</summary>
    public async Task<JsonElement> RequestAsync(HttpMethod method, string path, object body = null, int seconds = 20, string token = null)
    {
        using var request = new HttpRequestMessage(method, Url + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("ConciarNopCommerce");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = body is Upload upload ? upload.Content() : JsonContent.Create(body);
            await request.Content.LoadIntoBufferAsync();  // with a length: not every server takes chunks
        }

        int status;
        string text;
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            using var response = await http.SendAsync(request, patience.Token);
            status = (int)response.StatusCode;
            text = await response.Content.ReadAsStringAsync(patience.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new ConciarException("Conciar could not be reached. Try again in a moment.", 0, "unreachable");
        }

        JsonElement data = default;
        try
        {
            data = JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException)
        {
            // Not an answer of the API: handled below.
        }

        if (status is >= 200 and < 300 && data.ValueKind == JsonValueKind.Object)
            return data;

        throw new ConciarException(
            data.Text("message") ?? "Conciar could not handle this request. Try again in a moment.",
            status is >= 200 and < 300 ? 502 : status,
            data.Text("code") ?? data.Text("error") ?? "http_" + status,
            data.ValueKind == JsonValueKind.Object ? data : null);
    }

    /// <summary>
    /// A token that is valid now. A refresh token works once, so only one request may use it: the others
    /// wait for its result, no longer than they may take themselves.
    /// </summary>
    private async Task<string> TokenAsync(int seconds, string rejected = null)
    {
        var until = DateTime.UtcNow.AddSeconds(Math.Min(10, seconds));
        do
        {
            var tokens = await state.GetAsync<Tokens>(TOKENS, true) ?? throw new ConciarException("This shop is not connected to Conciar.", 401, "not_connected");
            if (tokens.Access != rejected && tokens.ExpiresUtc > DateTime.UtcNow.AddMinutes(1))
                return tokens.Access;

            string fresh = null;
            if (await locker.PerformActionWithLockAsync("Conciar.token", TimeSpan.FromSeconds(45), async () => fresh = await RefreshAsync(rejected, TimeSpan.FromMinutes(1))))
                return fresh;

            await Task.Delay(300);
        }
        while (DateTime.UtcNow < until);

        throw new ConciarException("Conciar could not be reached. Try again in a moment.", 0, "busy");
    }

    private async Task<string> RefreshAsync(string rejected, TimeSpan margin)
    {
        // Someone may have finished renewing just before this request got the lock.
        var tokens = await state.GetAsync<Tokens>(TOKENS, true) ?? throw new ConciarException("This shop is not connected to Conciar.", 401, "not_connected");
        if (tokens.Access != rejected && tokens.ExpiresUtc > DateTime.UtcNow + margin)
            return tokens.Access;

        try
        {
            var answer = await RequestAsync(HttpMethod.Post, "/oauth/token", new { grant_type = "refresh_token", client_id = tokens.ClientId, refresh_token = tokens.Refresh });

            return await StoreAsync(answer, tokens.ClientId);
        }
        catch (ConciarException e) when (e.Status is 400 or 401)
        {
            throw new ConciarException("The connection to Conciar has ended. Connect again.", 401, "not_connected");
        }
    }

    /// <summary>Keeps the answer of oauth/token and gives its access token.</summary>
    public async Task<string> StoreAsync(JsonElement answer, string clientId)
    {
        var tokens = new Tokens(clientId, answer.Text("access_token"), answer.Text("refresh_token"), DateTime.UtcNow.AddSeconds(answer.GetProperty("expires_in").GetInt64()));
        await state.SetAsync(TOKENS, tokens, true);

        return tokens.Access;
    }

    /// <summary>Renews long before the refresh token ends (30 days), so a quiet shop stays connected.</summary>
    public async Task KeepAliveAsync()
    {
        if (await state.GetAsync<Tokens>(TOKENS, true) is { } tokens && tokens.ExpiresUtc < DateTime.UtcNow.AddDays(7))
            await locker.PerformActionWithLockAsync("Conciar.token", TimeSpan.FromSeconds(45), () => RefreshAsync(null, TimeSpan.FromDays(7)));
    }

    public Task ForgetTokensAsync() => state.ForgetAsync(TOKENS, PROBLEM);

    private async Task ProblemAsync(string what)
    {
        if (await state.GetAsync<string>(PROBLEM) != what)
            await state.SetAsync(PROBLEM, what);
    }
}

public static class JsonElementExtensions
{
    /// <summary>The value of a property as text; null when it isn't there.</summary>
    public static string Text(this JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value.ToString()
            : null;
    }

    public static int? Number(this JsonElement element, string name) => (int?)element.Amount(name);

    public static bool Flag(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The entries of a list; none when it isn't there.</summary>
    public static IEnumerable<JsonElement> List(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    /// <summary>Conciar writes amounts as text with a point; null when there is none.</summary>
    public static decimal? Amount(this JsonElement element, string name)
    {
        return decimal.TryParse(element.Text(name), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var amount) ? amount : null;
    }
}
