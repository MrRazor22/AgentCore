using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AgentCore.Tool;

namespace CodeSharp.Tools;

public sealed class WebTools(HttpClient? httpClient = null)
{
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient();

    [Tool("SearchWeb", "Search the web or directly retrieve a URL.")]
    public async Task<string> SearchWeb(
        [Description("Search query keywords OR a full URL starting with http:// or https://.")] string query,
        [Description("Restrict or prioritize search results to a specific domain (ignored if query is a URL).")] string? domain = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Error: query cannot be empty.";
        query = query.Trim();

        if (Uri.TryCreate(query, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) CodeSharp/1.0");
                using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var content = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var plainText = WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(content, "<.*?>", " "), @"\s+", " ")).Trim();
                return OutputHelpers.HeadTail(plainText, maxChars: 15_000);
            }
            catch (Exception ex) { return $"Error fetching URL '{uri}': {ex.Message}"; }
        }

        try
        {
            var terms = string.IsNullOrWhiteSpace(domain) ? query : $"site:{domain} {query}";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(terms)}");
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) CodeSharp/1.0");
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var blocks = Regex.Matches(html, @"<div class=""result[^""]* body"">(.*?)</div>\s*</div>", RegexOptions.Singleline)
                .Select(m => (Html: m.Groups[1].Value, WithSnippet: true));
            var candidates = blocks.Any()
                ? blocks
                : Regex.Matches(html, @"<a class=""result__a""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline)
                    .Select(m => (Html: m.Value, WithSnippet: false));

            var sb = new StringBuilder();
            int count = 0;
            foreach (var (block, withSnippet) in candidates)
            {
                if (count >= 5) break;
                var link = Regex.Match(block, @"<a class=""result__a""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline);
                if (!link.Success) continue;

                var title = WebUtility.HtmlDecode(Regex.Replace(link.Groups[2].Value, "<.*?>", "")).Trim();
                var rawUrl = WebUtility.HtmlDecode(link.Groups[1].Value);
                var redirect = Regex.Match(rawUrl, @"uddg=([^&]+)");
                var url = redirect.Success ? Uri.UnescapeDataString(redirect.Groups[1].Value) : rawUrl;
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url)) continue;

                var snippetMatch = withSnippet ? Regex.Match(block, @"<a class=""result__snippet""[^>]*>(.*?)</a>", RegexOptions.Singleline) : Match.Empty;
                var snippet = snippetMatch.Success ? WebUtility.HtmlDecode(Regex.Replace(snippetMatch.Groups[1].Value, "<.*?>", "")).Trim() : (withSnippet ? string.Empty : "Snippet unavailable.");
                if (count == 0) sb.AppendLine($"Web search results for '{query}':\n");
                sb.AppendLine($"{++count}. {title}\n   URL: {url}\n   Snippet: {snippet}\n");
            }
            return count == 0 ? $"No web search results found for '{query}'." : sb.ToString().TrimEnd();
        }
        catch (Exception ex) { return $"Error performing web search: {ex.Message}"; }
    }
}
