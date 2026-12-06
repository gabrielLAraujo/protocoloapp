using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.AspNetCore.Antiforgery;

namespace ProtocoloApp.Api.Features.OAuth;

/// <summary>
/// The authorization page of the OAuth flow ("Conectar o Claude ao ProtocoloApp"): plain HTML rendered on the server, no
/// JavaScript, every echoed value HTML-encoded, framing forbidden. The stylesheet is <c>/oauth/style.css</c>.
/// </summary>
public static class AuthorizePage
{
    public const string StylePath = "/oauth/style.css";

    // Escapes the HTML-significant characters but keeps pt-BR letters readable (the default encoder escapes every non-ASCII one).
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Latin1Supplement, UnicodeRanges.GeneralPunctuation);

    // Same sober palette as the app's light theme.
    public const string Css = """
        :root { color-scheme: light; }
        * { box-sizing: border-box; }
        body { margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center; background: #f4f5f7; font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; color: #1f2328; }
        main { width: 100%; max-width: 400px; margin: 24px; padding: 28px 24px; background: #fff; border: 1px solid #d8dce1; border-radius: 12px; }
        h1 { font-size: 1.25rem; margin: 0 0 12px; }
        p { font-size: 0.95rem; line-height: 1.45; margin: 0 0 16px; color: #424a53; }
        label { display: block; font-size: 0.85rem; font-weight: 600; margin: 12px 0 6px; }
        input[type=email], input[type=password] { width: 100%; height: 44px; padding: 0 12px; border: 1px solid #c3c8cf; border-radius: 8px; font-size: 1rem; }
        .error { color: #b42318; background: #fef3f2; border: 1px solid #fecdca; border-radius: 8px; padding: 10px 12px; font-size: 0.9rem; }
        .actions { display: flex; gap: 12px; margin-top: 20px; }
        button { flex: 1; height: 44px; border-radius: 8px; font-size: 1rem; font-weight: 600; cursor: pointer; border: 1px solid #c3c8cf; background: #fff; color: #1f2328; }
        button.primary { background: #1f6feb; border-color: #1f6feb; color: #fff; }
        .client { font-weight: 600; color: #1f2328; }
        """;

    /// <summary>The form, with every parameter of the request in hidden fields and an antiforgery token.</summary>
    public static IResult Form(
        HttpContext http, IAntiforgery antiforgery, AuthorizeRequest request, string redirectUri, string clientName, string? error)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(antiforgery);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(redirectUri);

        var tokens = antiforgery.GetAndStoreTokens(http);
        var e = Encoder;
        var html = new StringBuilder();
        html.Append("<h1>Conectar o Claude ao ProtocoloApp</h1>");
        html.Append("<p><span class=\"client\">").Append(e.Encode(clientName)).Append("</span> poderá ver o seu dia e o ciclo e registrar check-ins, ")
            .Append("marcações, cardio e desvios da dieta. Você pode desconectar a qualquer momento em Configurações → Conexões.</p>");
        if (error is not null)
            html.Append("<p class=\"error\" role=\"alert\">").Append(e.Encode(error)).Append("</p>");
        html.Append("<form method=\"post\" action=\"/oauth/authorize\">");
        Hidden(html, e, tokens.FormFieldName, tokens.RequestToken);
        Hidden(html, e, "response_type", "code");
        Hidden(html, e, "client_id", request.ClientId);
        Hidden(html, e, "redirect_uri", redirectUri);
        Hidden(html, e, "code_challenge", request.CodeChallenge);
        Hidden(html, e, "code_challenge_method", request.CodeChallengeMethod);
        Hidden(html, e, "state", request.State);
        Hidden(html, e, "scope", request.Scope);
        Hidden(html, e, "resource", request.Resource);
        html.Append("<label for=\"email\">E-mail</label>")
            .Append("<input id=\"email\" name=\"email\" type=\"email\" autocomplete=\"username\" required>");
        html.Append("<label for=\"password\">Senha</label>")
            .Append("<input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required>");
        html.Append("<div class=\"actions\">")
            .Append("<button type=\"submit\" name=\"action\" value=\"deny\" formnovalidate>Cancelar</button>")
            .Append("<button type=\"submit\" name=\"action\" value=\"allow\" class=\"primary\">Permitir</button>")
            .Append("</div></form>");

        return Page(http, html.ToString(), StatusCodes.Status200OK, FormActionOf(redirectUri));
    }

    /// <summary>An error the user can only read (unknown client, wrong redirect URI, expired page): never a redirect.</summary>
    public static IResult Error(HttpContext http, string message, int statusCode = StatusCodes.Status400BadRequest)
    {
        ArgumentNullException.ThrowIfNull(http);

        var body = "<h1>Não foi possível conectar</h1><p class=\"error\" role=\"alert\">" + Encoder.Encode(message)
            + "</p><p>Volte ao Claude e tente conectar de novo.</p>";
        return Page(http, body, statusCode, null);
    }

    private static void Hidden(StringBuilder html, HtmlEncoder e, string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        html.Append("<input type=\"hidden\" name=\"").Append(e.Encode(name)).Append("\" value=\"").Append(e.Encode(value)).Append("\">");
    }

    // The redirect after the form goes to the client's origin: browsers apply form-action to that redirect too.
    private static string? FormActionOf(string redirectUri) =>
        Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    private static IResult Page(HttpContext http, string body, int statusCode, string? formActionOrigin)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'self'; form-action 'self'{(formActionOrigin is null ? "" : " " + formActionOrigin)}; frame-ancestors 'none'; base-uri 'none'";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Content-Type-Options"] = "nosniff";
        headers.CacheControl = "no-store";

        var html = "<!DOCTYPE html><html lang=\"pt-BR\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + "<title>ProtocoloApp — Conectar</title>"
            + $"<link rel=\"stylesheet\" href=\"{StylePath}\"></head><body><main>"
            + body
            + "</main></body></html>";
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, statusCode);
    }
}

/// <summary>The parameters of an authorization request (query of the GET, fields of the POST).</summary>
public sealed record AuthorizeRequest(
    string? ResponseType,
    string? ClientId,
    string? RedirectUri,
    string? CodeChallenge,
    string? CodeChallengeMethod,
    string? State,
    string? Scope,
    string? Resource)
{
    public static AuthorizeRequest From(Func<string, string?> get)
    {
        ArgumentNullException.ThrowIfNull(get);

        return new AuthorizeRequest(
            Clean(get("response_type")),
            Clean(get("client_id")),
            Clean(get("redirect_uri")),
            Clean(get("code_challenge")),
            Clean(get("code_challenge_method")),
            Clean(get("state")),
            Clean(get("scope")),
            Clean(get("resource")));
    }

    // Absurdly long values are cut, so nothing unbounded is echoed into the page or the redirect.
    private static string? Clean(string? value) =>
        string.IsNullOrEmpty(value) ? null : value.Length > 2048 ? value[..2048] : value;
}
