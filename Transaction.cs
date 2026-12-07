using System;
using System.Text.Json.Serialization;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace FinanceTracker.Mac;

public sealed class Transaction : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private Bitmap? _resolvedMerchantLogo;
    private bool _logoLookupCompleted;
    internal void SetResolvedMerchantLogo(Bitmap? logo)
    {
        _resolvedMerchantLogo = logo;
        _logoLookupCompleted = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MerchantLogo)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasMerchantLogo)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowMerchantInitials)));
    }
    internal bool LogoLookupCompleted => _logoLookupCompleted;
    internal bool HasBundledMerchantLogo => GetMerchantIdentity(Description).LogoAsset is not null;
    public DateTime? Date { get; set; }
    public string Description { get; set; } = "";
    public decimal? Amount { get; set; }
    public string Category { get; set; } = "Other";
    public bool NeedsReview { get; set; }
    public string? ReceiptImagePath { get; set; }
    [JsonIgnore] public string DateLabel => Date.HasValue && Date.Value > DateTime.MinValue ? Date.Value.ToString("MMM d, yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-CA")) : "DATE TO REVIEW";
    [JsonIgnore] public string AmountLabel => Amount.HasValue ? Amount.Value.ToString("+ $0.00;- $0.00;$0.00", System.Globalization.CultureInfo.GetCultureInfo("en-CA")).Replace("+ $", "+$").Replace("- $", "-$") : "AMOUNT TO REVIEW";
    [JsonIgnore] public string ReviewLabel => NeedsReview ? "Needs review" : "";

    // Merchant-style monogram tiles used by the transaction list.
    [JsonIgnore] public string MerchantInitials => GetMerchantIdentity(Description).Initials;
    [JsonIgnore] public IBrush MerchantColor => new SolidColorBrush(Color.Parse(GetMerchantIdentity(Description).Color));
    [JsonIgnore] public bool HasMerchantLogo => _resolvedMerchantLogo is not null || GetMerchantIdentity(Description).LogoAsset is not null;
    [JsonIgnore] public bool ShowMerchantInitials => !HasMerchantLogo;
    [JsonIgnore] public Bitmap? MerchantLogo => _resolvedMerchantLogo ?? LoadMerchantLogo(GetMerchantIdentity(Description).LogoAsset);

    private static readonly Dictionary<string, Bitmap> LogoCache = new(StringComparer.OrdinalIgnoreCase);
    private static Bitmap? LoadMerchantLogo(string? asset)
    {
        if (string.IsNullOrWhiteSpace(asset)) return null;
        if (LogoCache.TryGetValue(asset, out var cached)) return cached;
        try
        {
            using var stream = AssetLoader.Open(new Uri($"avares://FinanceTracker.Mac/Assets/{asset}"));
            var bitmap = new Bitmap(stream);
            LogoCache[asset] = bitmap;
            return bitmap;
        }
        catch { return null; }
    }
    [JsonIgnore] public IBrush MerchantForeground => Brushes.White;
    [JsonIgnore] public IBrush AmountForeground => Amount.GetValueOrDefault() >= 0 ? new SolidColorBrush(Color.Parse("#22C55E")) : new SolidColorBrush(Color.Parse("#F05259"));
    [JsonIgnore] public IBrush DateForeground => Amount.GetValueOrDefault() >= 0 ? new SolidColorBrush(Color.Parse("#22C55E")) : new SolidColorBrush(Color.Parse("#E05259"));

    private static (string Initials, string Color, string? LogoAsset) GetMerchantIdentity(string? raw)
    {
        var value = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (value.Contains("MARUGAME")) return ("M", "#A6AD52", null);
        // Square is only the payment processor prefix; keep the merchant text after it for logo lookup.
        if (value.Contains("HEYTEA")) return ("HY", "#A34E68", null);
        if (value.Contains("ESPRESSO")) return ("S*", "#66758F", null);
        if (value.Contains("E-TRANSFER") || value.Contains("INTERAC")) return ("E*", "#A9B2AC", null);
        if (value.Contains("T&T") || value.Contains("T AND T") || value.Contains("T&T SUPERMARKET")) return ("T&T", "#087B5B", "merchant-tnt.png");
        if (value.Contains("TIM HORTONS")) return ("TH", "#B45B42", null);
        if (value.Contains("STARBUCKS")) return ("S", "#087B5B", null);
        if (value.Contains("MCDONALD")) return ("M", "#C83B35", null);
        if (value.Contains("UBER")) return ("U", "#333333", null);
        if (value.Contains("AMAZON")) return ("a", "#D28A32", null);
        if (value.Contains("PRES/")) return ("P_", "#A65F50", null);
        if (value.Contains("UNKNOWN")) return ("UM", "#72549A", null);

        var letters = new string(value.Where(char.IsLetterOrDigit).Take(2).ToArray());
        if (letters.Length == 0) letters = "?";
        var palette = new[] { "#718096", "#8B6AA8", "#A06B59", "#527E78", "#8A8B54", "#657AA0" };
        var hash = value.Aggregate(17, (current, ch) => unchecked(current * 31 + ch));
        var color = palette[(hash & 0x7fffffff) % palette.Length];
        return (letters, color, null);
    }
}
