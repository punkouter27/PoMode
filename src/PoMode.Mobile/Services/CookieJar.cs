using System.Net;

namespace PoMode.Mobile.Services;

/// <summary>
/// Persists the API's guest session cookie in SecureStorage so the collection survives app restarts
/// and background upload wake-ups.
/// </summary>
public sealed class CookieJar(CookieContainer cookies, MobileConfig config)
{
    private const string Key = "pomode_session_cookies";

    private Uri Base => new(config.BaseUrl);

    public async Task RestoreAsync()
    {
        string? saved = await SecureStorage.Default.GetAsync(Key);
        foreach (string pair in (saved ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                cookies.Add(Base, new Cookie(pair[..eq], pair[(eq + 1)..]));
            }
        }
    }

    public Task SaveAsync()
        => SecureStorage.Default.SetAsync(Key, string.Join('\n', cookies.GetCookies(Base).Select(c => $"{c.Name}={c.Value}")));

    public void Clear()
    {
        foreach (Cookie cookie in cookies.GetCookies(Base))
        {
            cookie.Expired = true;
        }

        SecureStorage.Default.Remove(Key);
    }
}
