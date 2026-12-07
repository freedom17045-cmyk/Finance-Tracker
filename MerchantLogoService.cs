using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace FinanceTracker.Mac;

/// <summary>
/// Merchant logo resolver for a curated list of recognizable chain brands, including
/// popular and moderately well-known retailers (for example, PetSmart). Small local,
/// independent, ambiguous, or unrecognized merchants keep the existing coloured initials tile.
/// We do not run open-ended brand search because a plausible but incorrect logo is worse than a monogram.
/// </summary>
internal static class MerchantLogoService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(18) };
    private static readonly SemaphoreSlim Gate = new(3, 3);
    private static readonly string AppDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FinanceTracker");
    // Versioned cache prevents previously downloaded incorrect/fuzzy-match logos from being reused.
    private static readonly string CacheDirectory = Path.Combine(AppDirectory, "MerchantLogos-v3");
    private static readonly string ClientIdFile = Path.Combine(AppDirectory, "brandfetch-client-id.txt");

    private static readonly (string[] Names, string Domain)[] KnownBrands =
    {
        (new[] { "T&T", "T&T SUPERMARKET", "T AND T", "TNT SUPERMARKET" }, "tntsupermarket.com"),
        (new[] { "MARUGAME", "MARUGAME UDON" }, "marugame.com"),
        (new[] { "HEYTEA", "HEY TEA" }, "heytea.com"),
        (new[] { "TIM HORTONS", "TIM HORTON'S" }, "timhortons.ca"),
        (new[] { "STARBUCKS" }, "starbucks.com"),
        (new[] { "MCDONALD", "MCDONALD'S" }, "mcdonalds.com"),
        (new[] { "UBER EATS" }, "ubereats.com"), (new[] { "UBER" }, "uber.com"),
        (new[] { "AMAZON" }, "amazon.ca"), (new[] { "WALMART" }, "walmart.ca"),
        (new[] { "COSTCO" }, "costco.ca"),
        (new[] { "SHOPPERS DRUG MART", "SHOPPERS" }, "shoppersdrugmart.ca"),
        (new[] { "LOBLAWS" }, "loblaws.ca"), (new[] { "NO FRILLS" }, "nofrills.ca"),
        (new[] { "FOOD BASICS" }, "foodbasics.ca"), (new[] { "METRO" }, "metro.ca"),
        (new[] { "CANADIAN TIRE" }, "canadiantire.ca"), (new[] { "BEST BUY" }, "bestbuy.ca"),
        (new[] { "SUBWAY" }, "subway.com"), (new[] { "A&W" }, "aw.ca"),
        (new[] { "CHIPOTLE" }, "chipotle.com"), (new[] { "APPLE" }, "apple.com"),
        (new[] { "SHELL" }, "shell.ca"), (new[] { "ESSO" }, "esso.ca"),
        (new[] { "PETRO CANADA", "PETRO-CANADA" }, "petro-canada.ca"),
        (new[] { "IKEA" }, "ikea.com"), (new[] { "SEPHORA" }, "sephora.com"),
        (new[] { "TACO BELL" }, "tacobell.com"), (new[] { "PIZZA PIZZA" }, "pizzapizza.ca"),
        (new[] { "DOMINOS", "DOMINO'S" }, "dominos.com"),
        (new[] { "PAPA JOHNS", "PAPA JOHN'S" }, "papajohns.com"),
        (new[] { "KFC" }, "kfc.com"), (new[] { "BURGER KING" }, "burgerking.com"),
        (new[] { "DOLLARAMA" }, "dollarama.com"), (new[] { "H&M" }, "hm.com"),
        (new[] { "UNIQLO" }, "uniqlo.com"), (new[] { "NIKE" }, "nike.com"),
        (new[] { "ADIDAS" }, "adidas.com"),
        (new[] { "DOORDASH" }, "doordash.com"),
        (new[] { "SKIP THE DISHES", "SKIPTHEDISHES" }, "skipthedishes.com"),
        (new[] { "LYFT" }, "lyft.com"),
        (new[] { "NETFLIX" }, "netflix.com"),
        (new[] { "SPOTIFY" }, "spotify.com"),
        (new[] { "DISNEY PLUS", "DISNEY+" }, "disneyplus.com"),
        (new[] { "GOOGLE" }, "google.com"),
        (new[] { "MICROSOFT", "XBOX" }, "microsoft.com"),
        (new[] { "PLAYSTATION", "PSN" }, "playstation.com"),
        (new[] { "NINTENDO" }, "nintendo.com"),
        (new[] { "INDIGO", "CHAPTERS" }, "indigo.ca"),
        (new[] { "LCBO" }, "lcbo.com"),
        (new[] { "WINNERS" }, "winners.ca"),
        (new[] { "MARSHALLS" }, "marshalls.ca"),
        (new[] { "PETSMART", "PET SMART", "PETSMART CANADA" }, "petsmart.com"),
        (new[] { "PET VALU", "PETVALU" }, "petvalu.com"),
        (new[] { "STAPLES" }, "staples.ca"),
        (new[] { "SPORT CHEK", "SPORTCHEK" }, "sportchek.ca"),
        (new[] { "MARKS", "MARK'S" }, "marks.com"),
        (new[] { "HOME DEPOT" }, "homedepot.ca"),
        (new[] { "LOWES", "LOWE'S" }, "lowes.ca"),
        (new[] { "AIR CANADA" }, "aircanada.com"),
        (new[] { "WESTJET" }, "westjet.com")
    };

    public static async Task ResolveForTransactionsAsync(IEnumerable<Transaction> transactions)
    {
        Directory.CreateDirectory(CacheDirectory);
        var groups = transactions
            .Where(t => !t.LogoLookupCompleted && !string.IsNullOrWhiteSpace(t.Description))
            .Select(t => (Transaction: t, Merchant: NormalizeMerchant(t.Description)))
            .Where(x => x.Merchant.Length >= 2 && !IsUnresolvable(x.Merchant))
            .GroupBy(x => x.Merchant, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var group in groups)
        {
            await Gate.WaitAsync();
            try
            {
                string? path = await GetLogoPathAsync(group.Key);
                Bitmap? bitmap = null;
                if (path is not null)
                {
                    try { using var stream = File.OpenRead(path); bitmap = new Bitmap(stream); }
                    catch { try { File.Delete(path); } catch { } }
                }
                foreach (var item in group)
                {
                    var tx = item.Transaction;
                    Dispatcher.UIThread.Post(() => tx.SetResolvedMerchantLogo(bitmap));
                }
            }
            finally { Gate.Release(); }
        }
    }

    private static async Task<string?> GetLogoPathAsync(string merchant)
    {
        // Check the allowlist before consulting cache so logos from an older, broader
        // search implementation cannot appear for small or unrecognized merchants.
        string? domain = FindKnownDomain(merchant);
        if (string.IsNullOrWhiteSpace(domain) || !Regex.IsMatch(domain, @"^[a-z0-9.-]+\.[a-z]{2,}$", RegexOptions.IgnoreCase)) return null;

        string cacheIdentity = $"verified-domain-v3|{domain}|{merchant}";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheIdentity)))[..24];
        string file = Path.Combine(CacheDirectory, hash + ".brand-image");
        if (File.Exists(file) && new FileInfo(file).Length > 300) return file;

        string? clientId = GetClientId();
        if (string.IsNullOrWhiteSpace(clientId)) return null;

        // The domain is selected only from the curated exact-name allowlist above.
        // Do not search arbitrary transaction text: that can return a different company with a similar name.
        // Brandfetch's domain endpoint returns the brand's square icon/mark, designed for avatar tiles.
        string url = $"https://cdn.brandfetch.io/domain/{Uri.EscapeDataString(domain)}?c={Uri.EscapeDataString(clientId)}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("FinanceTracker/1.0");
            request.Headers.Accept.ParseAdd("image/webp,image/png,image/jpeg,image/*;q=0.8");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode) return null;
            string media = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!media.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            byte[] bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length < 300 || bytes.Length > 3_000_000) return null;
            // Avalonia/Skia decodes PNG, JPEG and WebP from a stream. Validate common image signatures.
            bool valid = (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                || (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                || (bytes.Length > 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP");
            if (!valid) return null;
            await File.WriteAllBytesAsync(file, bytes);
            return file;
        }
        catch { return null; }
    }

    private static string? GetClientId()
    {
        string? fromEnvironment = Environment.GetEnvironmentVariable("BRANDFETCH_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment.Trim();
        try
        {
            if (File.Exists(ClientIdFile)) return File.ReadAllText(ClientIdFile).Trim();
            string bundledFile = Path.Combine(AppContext.BaseDirectory, "brandfetch-client-id.txt");
            return File.Exists(bundledFile) ? File.ReadAllText(bundledFile).Trim() : null;
        }
        catch { return null; }
    }

    private static string? FindKnownDomain(string merchant)
    {
        string normalized = Collapse(merchant);
        foreach (var brand in KnownBrands.OrderByDescending(x => x.Names.Max(n => n.Length)))
            foreach (string alias in brand.Names)
            {
                string candidate = Collapse(alias);
                if (normalized.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(candidate + " #", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase))
                    return brand.Domain;
            }
        return null;
    }

    private static string NormalizeMerchant(string description)
    {
        string value = description.Trim().ToUpperInvariant();
        value = Regex.Replace(value, @"^(SQ\s*\*\s*|TST\s*\*\s*|SP\s*\*\s*|PAYPAL\s*\*\s*)", "");
        value = Regex.Replace(value, @"\s+(TORONTO|MARKHAM|RICHMOND HILL|ON|CANADA)\b.*$", "");
        value = value.Replace("...", " ").Replace("_", " ").Replace("*", " ");
        return Regex.Replace(value, @"\s+", " ").Trim(' ', '-', '_');
    }

    private static string Collapse(string value) => Regex.Replace(value.ToUpperInvariant(), @"[^A-Z0-9&]+", " ").Trim();
    private static bool IsUnresolvable(string merchant) => merchant.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase)
        || merchant.Contains("E-TRANSFER", StringComparison.OrdinalIgnoreCase) || merchant.Contains("INTERAC", StringComparison.OrdinalIgnoreCase)
        || merchant.StartsWith("PRES/", StringComparison.OrdinalIgnoreCase);
}
