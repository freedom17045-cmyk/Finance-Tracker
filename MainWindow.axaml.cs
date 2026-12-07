using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using IOPath = System.IO.Path;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace FinanceTracker.Mac;

public partial class MainWindow : Window
{
    private readonly ChatGptConnection _chat = new();
    private readonly List<Transaction> _transactions = new();
    private readonly HashSet<Transaction> _selectedTransactions = new();
    private readonly string _dataDirectory = IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FinanceTracker");
    private string DataFile => IOPath.Combine(_dataDirectory, "transactions.json");
    private string BudgetsFile => IOPath.Combine(_dataDirectory, "budgets.json");
    private string GoalFile => IOPath.Combine(_dataDirectory, "goal.json");
    private readonly Dictionary<string, decimal> _budgets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBox> _budgetInputs = new(StringComparer.OrdinalIgnoreCase);
    private bool _budgetGenerating;
    private bool _uiReady;
    private string _selectedMonth = DateTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    private string? _selectedProductImagePath;
    private Bitmap? _selectedProductBitmap;

    // Transaction-page controls are created together in the page so there is no
    // separate dashboard sidebar competing for width.
    private TextBox ShopCompanyBox = new();
    private TextBox QuickAmountBox = new();
    private DatePicker QuickDatePicker = new();
    private Button ExpenseModeButton = new();
    private Button IncomeModeButton = new();
    private TextBlock ConnectionStatus = new();
    private Button DisconnectChatGPTButton = new();
    private TextBlock ProductImageEmptyText = new();
    private Image ProductImagePreview = new();
    private TextBlock ProductImageStatusText = new();
    private TextBlock QuickAddNetText = new();
    private TextBlock QuickAddSpentText = new();

    public MainWindow()
    {
        InitializeComponent();
        StatusText.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBlock.TextProperty)
                StatusBadge.IsVisible = !string.IsNullOrWhiteSpace(StatusText.Text);
        };
        Directory.CreateDirectory(_dataDirectory);
        LoadTransactions();
        ReclassifyExistingTransactions();
        LoadBudgets();
        RefreshList();
        RefreshChatGPTConnectionUi();
        _uiReady = true;
        ApplyResponsiveLayout();
    }

    private void Window_SizeChanged(object? sender, SizeChangedEventArgs e) => ApplyResponsiveLayout();

    // Avalonia can measure the dashboard before the chart receives its final size.
    // Redraw on the chart's actual size so the plot always fills the available panel.
    private void SpendingChartCanvas_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_uiReady || e.NewSize.Width < 300 || e.NewSize.Height < 180) return;
        var month = DateTime.ParseExact(_selectedMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DrawSpendingChart(month);
    }

    // Preserve the 1600px Windows reference proportions while allowing the Mac window
    // to contract and expand without letting either side panel consume the chart area.
    private void ApplyResponsiveLayout()
    {
        if (!_uiReady || ShellGrid is null || ShellGrid.ColumnDefinitions.Count < 3) return;
        double width = Bounds.Width > 0 ? Bounds.Width : 1600;
        double rail = Math.Clamp(width * 0.0337, 48, 60);
        double watchlist = Math.Clamp(width * 0.173, 220, 300);
        ShellGrid.ColumnDefinitions[0].Width = new GridLength(rail);
        ShellGrid.ColumnDefinitions[1].Width = new GridLength(watchlist);
    }

    private async void ChooseProductImage_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a product photo",
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Image files") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp" } } }
            });
            if (files.Count == 0) return;
            var file = files[0];
            string extension = IOPath.GetExtension(file.Name);
            string destination = IOPath.Combine(IOPath.GetTempPath(), "financetracker-product-" + Guid.NewGuid().ToString("N") + extension);
            await using (var source = await file.OpenReadAsync())
            await using (var output = File.Create(destination))
                await source.CopyToAsync(output);
            if (_selectedProductImagePath is not null && File.Exists(_selectedProductImagePath))
                try { File.Delete(_selectedProductImagePath); } catch { }
            _selectedProductImagePath = destination;
            _selectedProductBitmap?.Dispose();
            _selectedProductBitmap = new Bitmap(destination);
            ProductImagePreview.Source = _selectedProductBitmap;
            ProductImagePreview.IsVisible = true;
            ProductImageEmptyText.IsVisible = false;
            ProductImageStatusText.Text = file.Name;
            StatusText.Text = "Product photo selected. Choose Identify item & find price with AI.";
        }
        catch (Exception ex)
        {
            ProductImageStatusText.Text = "Could not load image: " + ex.Message;
            StatusText.Text = "Product image selection failed.";
        }
    }

    private async void IdentifyProductImage_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedProductImagePath) || !File.Exists(_selectedProductImagePath))
        {
            StatusText.Text = "Choose a product image first.";
            return;
        }
        if (!_chat.IsConnected)
        {
            StatusText.Text = "Connect ChatGPT first to identify a product and research its price.";
            return;
        }
        try
        {
            ProductImageStatusText.Text = "Identifying product and researching a Canadian price…";
            const string prompt = """
Inspect the product in this image. Identify the most likely exact product and search the web for its current price in Canada, preferably CAD and a Canadian retailer. Do not guess a price if you cannot find a reliable match. Return JSON only in this schema: {"product":"name","brand":"brand or empty","price_cad":12.34,"retailer":"retailer","url":"source URL","confidence":"high|medium|low","notes":"short explanation"}. If no reliable price is found, set price_cad to null and explain in notes. Do not add tax unless the source explicitly includes it.
""";
            string raw = await _chat.SendPromptWithImageAndWebSearchAsync(prompt, _selectedProductImagePath);
            int first = raw.IndexOf('{'), last = raw.LastIndexOf('}');
            if (first < 0 || last <= first) throw new FormatException("ChatGPT did not return structured product details.");
            using var document = JsonDocument.Parse(raw.Substring(first, last - first + 1));
            var root = document.RootElement;
            string product = root.TryGetProperty("product", out var productValue) ? productValue.GetString() ?? "" : "";
            string brand = root.TryGetProperty("brand", out var brandValue) ? brandValue.GetString() ?? "" : "";
            string retailer = root.TryGetProperty("retailer", out var retailerValue) ? retailerValue.GetString() ?? "" : "";
            string notes = root.TryGetProperty("notes", out var notesValue) ? notesValue.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(product)) ShopCompanyBox.Text = string.IsNullOrWhiteSpace(brand) ? product : brand + " " + product;
            if (root.TryGetProperty("price_cad", out var priceValue) && priceValue.ValueKind == JsonValueKind.Number && priceValue.TryGetDecimal(out var price) && price > 0)
            {
                QuickAmountBox.Text = price.ToString("0.00", CultureInfo.InvariantCulture);
                ProductImageStatusText.Text = $"{product} · {price:C2} CAD · {retailer}. {notes}";
            }
            else ProductImageStatusText.Text = $"{product} · No reliable Canadian price found. {notes}";
            StatusText.Text = "Product identification finished. Verify the result before adding it as a transaction.";
        }
        catch (Exception ex)
        {
            ProductImageStatusText.Text = "Product lookup failed: " + ex.Message;
            StatusText.Text = "Could not identify product.";
        }
    }

    private void Navigate_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string page) return;
        var nav = new (string Page, Button Button, Border Marker)[]
        {
            ("Dashboard", NavOverviewButton, MarkerOverview),
            ("Transactions", NavTransactionsButton, MarkerTransactions),
            ("Categories", NavCategoriesButton, MarkerCategories),
            ("Trends", NavTrendsButton, MarkerTrends),
            ("Budgets", NavBudgetsButton, MarkerBudgets),
            ("Forecast", NavForecastButton, MarkerForecast),
            ("Assistant", NavAssistantButton, MarkerAssistant),
            ("Reports", NavReportsButton, MarkerReports),
            ("Add Transaction", NavAddButton, MarkerAdd),
            ("Settings", NavSettingsButton, MarkerSettings)
        };
        foreach (var item in nav)
        {
            bool active = item.Page == page;
            item.Button.Background = Brush(active ? "#333333" : "Transparent");
            item.Marker.IsVisible = active;
            if (item.Button.Content is Grid content && content.Children.Count > 1 && content.Children[1] is Border tile)
            {
                tile.Background = Brush(active ? "#333333" : "Transparent");
                if (tile.Child is Avalonia.Controls.Shapes.Path icon)
                    icon.Fill = Brush(active ? "#FFFFFF" : "#A0A0A0");
            }
        }
        PageTitleText.Text = page == "Budgets" ? "Auto Budget" : page;
        bool overview = page == "Dashboard";
        TransactionSidebar.IsVisible = page != "Assistant";
        ShellGrid.ColumnDefinitions[1].Width = new GridLength(page == "Assistant" ? 0 : 267);
        DashboardContent.IsVisible = overview;
        AlternatePageHost.IsVisible = !overview;
        if (!overview) AlternatePageHost.Content = BuildPage(page);
        StatusText.Text = "";
    }

    private Control BuildTransactionsPage()
    {
        // Compact transaction workspace: management actions, a small import
        // toolbar, and a full-width history table. Adding is available from the
        // dedicated Add Transaction navigation item.
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Margin = new Thickness(22, 16, 22, 18),
            RowSpacing = 8
        };

        // Flat, aligned transaction controls with restrained accents.
        var manageCard = new Border
        {
            Background = Brush("#191919"), BorderBrush = Brush("#383838"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Padding = new Thickness(12, 5)
        };
        var manage = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150,150"), ColumnSpacing = 6 };
        manage.Children.Add(new TextBlock { Text = "Transaction management", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brush("#EDEDED"), VerticalAlignment = VerticalAlignment.Center });
        var removeTop = TransactionToolbarButton("Remove selected", "M5,7 H19 M9,7 V4 H15 V7 M7,7 L8,20 H16 L17,7 M10,10 V17 M14,10 V17", "#D4D4D8", "#303030", "#303030");
        removeTop.Click += RemoveSelectedTransactions_Click;
        Grid.SetColumn(removeTop, 1); manage.Children.Add(removeTop);
        var clearTop = TransactionToolbarButton("Clear all", "M6,6 L18,18 M18,6 L6,18", "#F08088", "#201517", "#503035");
        clearTop.Click += ClearTransactions_Click;
        Grid.SetColumn(clearTop, 2); manage.Children.Add(clearTop);
        manageCard.Child = manage;
        root.Children.Add(manageCard);

        var actionsCard = new Border
        {
            Background = Brush("#191919"), BorderBrush = Brush("#383838"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Padding = new Thickness(12, 5)
        };
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150,150"), ColumnSpacing = 6 };
        actions.Children.Add(new TextBlock { Text = "Import transactions", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brush("#EDEDED"), VerticalAlignment = VerticalAlignment.Center });
        var csvButton = TransactionToolbarButton("Import Bank CSV", "M12,16 V3 M7,8 L12,3 L17,8 M4,15 V21 H20 V15", "#A8E5C0", "#14221A", "#2B4936");
        csvButton.Click += ImportCsv_Click; Grid.SetColumn(csvButton, 1); actions.Children.Add(csvButton);
        var imageImportButton = TransactionToolbarButton("Import screenshots", "M3,4 H21 V20 H3 Z M3,16 L9,10 L14,15 L17,12 L21,16", "#D4D4D8", "#303030", "#303030");
        imageImportButton.Click += ImportImages_Click; Grid.SetColumn(imageImportButton, 2); actions.Children.Add(imageImportButton);
        actionsCard.Child = actions;
        Grid.SetRow(actionsCard, 1); root.Children.Add(actionsCard);

        var historyCard = new Border
        {
            Background = Brush("#191919"), BorderBrush = Brush("#383838"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Padding = new Thickness(10, 10, 10, 8)
        };
        var history = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 7, 10, 12) };
        toolbar.Children.Add(new TextBlock { Text = "Transaction history", FontSize = 17, FontWeight = FontWeight.SemiBold, Foreground = Brush("#F0F0F2"), VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock { Text = $"{_transactions.Count} transactions", FontSize = 11, Foreground = Brush("#A0A0A0"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        Grid.SetColumn(count, 1); toolbar.Children.Add(count);
        history.Children.Add(toolbar);

        var headings = new Grid { ColumnDefinitions = new ColumnDefinitions("46,116,*,164,116"), Margin = new Thickness(12, 0, 18, 0) };
        headings.Children.Add(TableHeader("", 0));

        headings.Children.Add(TableHeader("DATE", 1));
        headings.Children.Add(TableHeader("DESCRIPTION", 2));
        headings.Children.Add(TableHeader("CATEGORY", 3));
        headings.Children.Add(TableHeader("AMOUNT", 4, HorizontalAlignment.Right));
        Grid.SetRow(headings, 1); history.Children.Add(headings);

        var rows = new StackPanel { Spacing = 0 };
        foreach (var transaction in _transactions.OrderByDescending(x => x.Date ?? DateTime.MinValue))
            rows.Children.Add(CreateTransactionTableRow(transaction));
        if (_transactions.Count == 0)
            rows.Children.Add(new TextBlock { Text = "No transactions", Foreground = Brush("#A0A0A0"), FontSize = 13, Margin = new Thickness(18, 24) });
        var scroll = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2); history.Children.Add(scroll);
        historyCard.Child = history;
        Grid.SetRow(historyCard, 2); root.Children.Add(historyCard);
        return root;
    }

    private Button TransactionToolbarButton(string label, string geometry, string foreground, string background, string border)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(geometry), Stroke = Brush(foreground), StrokeThickness = 1.6, Width = 13, Height = 13, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return new Button { Content = content, Height = 30, Padding = new Thickness(8, 3), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(3), Background = Brush(background), BorderBrush = Brush(border), BorderThickness = new Thickness(1), Foreground = Brush(foreground) };
    }

    private TextBlock TableHeader(string text, int column, HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        var label = new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brush("#A0A0A0"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = alignment, Margin = new Thickness(8, 10, 8, 10) };
        Grid.SetColumn(label, column);
        return label;
    }

    private Control CreateTransactionTableRow(Transaction transaction)
    {
        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("46,116,*,164,116"), MinHeight = 48, Margin = new Thickness(8, 0, 18, 0) };
        var logoFrame = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(8), Background = Brushes.White, Padding = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
        if (transaction.MerchantLogo is { } logo) logoFrame.Child = new Image { Source = logo, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        else logoFrame.Child = new Border { Background = transaction.MerchantColor, CornerRadius = new CornerRadius(6), Child = new TextBlock { Text = transaction.MerchantInitials, Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        rowGrid.Children.Add(logoFrame);


        var date = new TextBlock { Text = transaction.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—", FontSize = 12, Foreground = Brush("#E1E1E4"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
        Grid.SetColumn(date, 1); rowGrid.Children.Add(date);
        var description = new TextBlock { Text = transaction.Description, FontSize = 12, Foreground = Brush("#E1E1E4"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(description, 2); rowGrid.Children.Add(description);
        var category = transaction.Category ?? "Other"; var categoryColor = CategoryColor(category);
        var pill = new Border { Background = Brush("#28" + categoryColor[1..]), CornerRadius = new CornerRadius(13), Padding = new Thickness(9, 4), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = Brush(categoryColor), VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = category, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brush(categoryColor), VerticalAlignment = VerticalAlignment.Center } } } };
        Grid.SetColumn(pill, 3); rowGrid.Children.Add(pill);
        var amount = new TextBlock { Text = transaction.AmountLabel, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = transaction.Amount.GetValueOrDefault() >= 0 ? Brush("#22C55E") : Brush("#E05259"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
        Grid.SetColumn(amount, 4); rowGrid.Children.Add(amount);
        var separator = new Border { BorderBrush = Brush("#383838"), BorderThickness = new Thickness(0, 0, 0, 1), Child = rowGrid };
        separator.Background = _selectedTransactions.Contains(transaction) ? Brush("#15345A") : Brushes.Transparent;
        separator.PointerPressed += (_, _) => { if (!_selectedTransactions.Add(transaction)) _selectedTransactions.Remove(transaction); separator.Background = _selectedTransactions.Contains(transaction) ? Brush("#15345A") : Brushes.Transparent; };
        return separator;
    }

    private async Task ChooseTransactionReceiptImageAsync(Transaction transaction)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach an image to this transaction",
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Image files") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.heic" } } }
            });
            if (files.Count == 0) return;
            string folder = IOPath.Combine(_dataDirectory, "transaction-images"); Directory.CreateDirectory(folder);
            string extension = IOPath.GetExtension(files[0].Name);
            string destination = IOPath.Combine(folder, Guid.NewGuid().ToString("N") + extension);
            await using (var input = await files[0].OpenReadAsync())
            await using (var output = File.Create(destination)) await input.CopyToAsync(output);
            transaction.ReceiptImagePath = destination;
            SaveTransactions();
            if (AlternatePageHost.IsVisible) AlternatePageHost.Content = BuildTransactionsPage();
            StatusText.Text = $"Image attached to {transaction.Description}.";
        }
        catch (Exception ex) { StatusText.Text = "Could not attach transaction image: " + ex.Message; }
    }

    // Shared category palette used by both the transaction table and Category Screener.
    private static string CategoryColor(string category) => category.Trim().ToLowerInvariant() switch
    {
        "shopping" => "#E84B83",
        "bills" => "#438BEE",
        "transportation" => "#F29A43",
        "restaurants" => "#E7C52E",
        "groceries" => "#38A878",
        "income" => "#36B978",
        "refunds" => "#36B978",
        "other" => "#9299A3",
        _ => "#9299A3"
    };

    private void RemoveSelectedTransactions_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedTransactions.Count == 0) { StatusText.Text = "Select one or more transactions first."; return; }
        int removed = _transactions.RemoveAll(t => _selectedTransactions.Contains(t));
        _selectedTransactions.Clear(); SaveTransactions(); RefreshList();
        StatusText.Text = $"Removed {removed} transaction(s).";
        if (AlternatePageHost.IsVisible) AlternatePageHost.Content = BuildTransactionsPage();
    }

    private async void ClearTransactions_Click(object? sender, RoutedEventArgs e)
    {
        if (_transactions.Count == 0) return;
        var dialog = new Window
        {
            Title = "Clear transaction history", Width = 390, Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false, Background = Brush("#191919")
        };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        panel.Children.Add(new TextBlock { Text = "Delete all saved transactions? This cannot be undone.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("#EDEDEF"), FontSize = 13 });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = "Cancel", MinWidth = 86 };
        cancel.Click += (_, _) => dialog.Close(false);
        var confirm = new Button { Content = "Clear all", MinWidth = 86, Background = Brush("#7F252B") };
        confirm.Click += (_, _) => dialog.Close(true);
        actions.Children.Add(cancel); actions.Children.Add(confirm); panel.Children.Add(actions); dialog.Content = panel;
        bool confirmed = await dialog.ShowDialog<bool>(this);
        if (!confirmed) return;
        int count = _transactions.Count;
        _transactions.Clear(); _selectedTransactions.Clear(); SaveTransactions(); RefreshList();
        StatusText.Text = $"Cleared {count} transaction(s).";
        if (AlternatePageHost.IsVisible) AlternatePageHost.Content = BuildTransactionsPage();
    }

    private Control BuildPage(string page)
    {
        var stack = new StackPanel { Spacing = 16, Margin = new Thickness(28, 24, 28, 28) };
        switch (page)
        {
            case "Transactions":
            case "Add Transaction":
                return BuildTransactionsPage();
            case "Categories":
                stack.Children.Add(Heading("Category breakdown"));
                var expenses = _transactions.Where(t => t.Amount < 0).ToList();
                decimal totalSpent = -expenses.Sum(t => t.Amount.GetValueOrDefault());
                foreach (var category in SpendingCategories)
                {
                    var items = expenses.Where(t => CategoryName(t) == category).ToList();
                    decimal spent = -items.Sum(t => t.Amount.GetValueOrDefault());
                    if (spent <= 0m) continue;
                    stack.Children.Add(CategoryDetails(category, items, spent, totalSpent, ""));
                }
                if (totalSpent == 0m) stack.Children.Add(InsightText("No expenses recorded.", 12));
                break;
            case "Forecast": return BuildForecastPage();
            case "Assistant": return BuildAssistantPage(true);
            case "Trends":
                return BuildTrendsPage();
            case "Budgets":
                return BuildAutoBudgetPage();
            case "Reports":
                stack.Children.Add(Heading("Monthly reports"));
                var datedRows = _transactions.Where(t => t.Date.HasValue && t.Amount.HasValue).ToList();
                foreach (var group in datedRows.GroupBy(t => new DateTime(t.Date!.Value.Year, t.Date.Value.Month, 1)).OrderByDescending(g => g.Key))
                {
                    decimal inc = group.Where(t => t.Amount > 0).Sum(t => t.Amount.GetValueOrDefault());
                    decimal spent = -group.Where(t => t.Amount < 0).Sum(t => t.Amount.GetValueOrDefault());
                    var top = group.Where(t => t.Amount < 0).GroupBy(CategoryName).OrderByDescending(g => -g.Sum(t => t.Amount.GetValueOrDefault())).FirstOrDefault();
                    stack.Children.Add(CardRow(group.Key.ToString("MMMM yyyy"), $"Income {inc:C2} · Spending {spent:C2} · Net {inc-spent:C2} · {group.Count()} transactions" + (top == null ? "" : $" · Highest category: {top.Key}")));
                }
                if (datedRows.Count == 0) stack.Children.Add(CardRow("No reports available", ""));
                break;
            case "Goals":
                stack.Children.Add(Heading("Savings goal"));
                var goalData = LoadGoal();
                var goalNameBox = new TextBox { Text = goalData.Name, Watermark = "Goal name" };
                var targetBox = new TextBox { Text = goalData.Target > 0 ? goalData.Target.ToString("0.00", CultureInfo.InvariantCulture) : "", Watermark = "Target amount (CAD)" };
                var savedBox = new TextBox { Text = goalData.Saved.ToString("0.00", CultureInfo.InvariantCulture), Watermark = "Amount saved (CAD)" };
                stack.Children.Add(goalNameBox); stack.Children.Add(targetBox); stack.Children.Add(savedBox);
                if (goalData.Target > 0) stack.Children.Add(CardRow("Current progress", $"{Math.Clamp(goalData.Saved / goalData.Target * 100m, 0m, 100m):0.0}% · {(goalData.Target-goalData.Saved > 0 ? (goalData.Target-goalData.Saved).ToString("C2") + " to go" : "Goal reached")}"));
                stack.Children.Add(ActionButton("Save savings goal", (_, _) => SaveGoal(goalNameBox.Text, targetBox.Text, savedBox.Text)));
                break;
            default:
                stack.Children.Add(Heading("Data management"));
                var settingsActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                settingsActions.Children.Add(ActionButton("Import CSV", ImportCsv_Click));
                settingsActions.Children.Add(ActionButton(_chat.ChatGptConnected ? "Reconnect ChatGPT" : "Connect ChatGPT", ConnectChatGPT_Click));
                if (_chat.ChatGptConnected)
                    settingsActions.Children.Add(ActionButton("Sign out", DisconnectChatGPT_Click));
                stack.Children.Add(settingsActions);
                stack.Children.Add(CardRow("ChatGPT connection", _chat.ChatGptStatus));
                stack.Children.Add(CardRow("TD automatic import", "Unavailable on macOS"));
                break;
        }

        return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Background = Brush("#101010") };
    }

    private static readonly string[] SpendingCategories = { "Other", "Transportation", "Restaurants", "Groceries", "Shopping", "Bills" };
    private static string CategoryName(Transaction t) => SpendingCategories.FirstOrDefault(c => string.Equals(c, t.Category?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Other";

    private Control CategoryDetails(string category, IEnumerable<Transaction> transactions, decimal amount, decimal total, string detailLabel)
    {
        var items = transactions.Where(t => t.Amount < 0).OrderByDescending(t => t.Date).ToList();
        var color = CategoryColor(category);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 12 };
        header.Children.Add(InsightText(category, 14, color, true));
        var value = InsightText(Cad(amount), 14, color, true); Grid.SetColumn(value, 1); header.Children.Add(value);
        var arrow = InsightText("▾", 14); Grid.SetColumn(arrow, 2); header.Children.Add(arrow);
        var details = new StackPanel { Spacing = 6, IsVisible = false };
        var button = new Button { Content = header, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = Brush("#242424"), Padding = new Thickness(10) };
        button.Click += (_, _) => { details.IsVisible = !details.IsVisible; arrow.Text = details.IsVisible ? "▴" : "▾"; };
        details.Children.Add(InsightText(string.IsNullOrEmpty(detailLabel) ? $"{items.Count} expenses" : detailLabel, 11));
        foreach (var t in items)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*,Auto"), ColumnSpacing = 10 };
            var logo = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(5), Background = t.MerchantColor, ClipToBounds = true };
            logo.Child = t.MerchantLogo is { } bitmap ? new Image { Source = bitmap, Stretch = Stretch.Uniform } : new TextBlock { Text = t.MerchantInitials, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 10 };
            row.Children.Add(logo);
            var labels = new StackPanel { Children = { InsightText(t.Description, 12, "#EDEDED"), InsightText(t.DateLabel, 10) } }; Grid.SetColumn(labels, 1); row.Children.Add(labels);
            var cost = InsightText(t.AmountLabel, 12, "#E05259", true); Grid.SetColumn(cost, 2); row.Children.Add(cost);
            details.Children.Add(new Border { Child = row, Padding = new Thickness(6), BorderBrush = Brush("#303030"), BorderThickness = new Thickness(0,0,0,1) });
        }
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = total > 0 ? (double)(amount / total * 100) : 0, Height = 5, Foreground = Brush(color), Background = Brush("#303030") };
        return InsightPanel(new StackPanel { Spacing = 8, Children = { button, bar, details } }, 10);
    }

    private Control BuildAutoBudgetPage()
    {
        _budgetInputs.Clear();
        var stack = new StackPanel { Spacing = 16, Margin = new Thickness(24, 16, 24, 24) };
        var month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var rows = _transactions.Where(t => t.Date >= month && t.Date < month.AddMonths(1) && t.Amount.HasValue && !t.NeedsReview).ToList();
        decimal income = rows.Where(t => t.Amount > 0).Sum(t => t.Amount.GetValueOrDefault());
        decimal spent = -rows.Where(t => t.Amount < 0).Sum(t => t.Amount.GetValueOrDefault());
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(Heading(month.ToString("MMMM yyyy")));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var generate = ActionButton("Generate budget", GenerateBudget_Click);
        generate.Background = Brush("#303030"); generate.Foreground = Brush("#EDEDEF"); generate.Padding = new Thickness(12, 7);
        generate.IsEnabled = !_budgetGenerating;
        actions.Children.Add(generate); actions.Children.Add(ActionButton("Save budget", SaveBudgets_Click));
        Grid.SetColumn(actions, 1); header.Children.Add(actions); stack.Children.Add(header);
        var summary = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 10 };
        TextBlock Metric(string label, int column, string color)
        {
            var value = new TextBlock { FontSize = 25, FontWeight = FontWeight.SemiBold, Foreground = Brush(color) };
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Brush("#A0A0A0") }); panel.Children.Add(value);
            var card = new Border { Background = Brush("Transparent"), BorderBrush = Brush("#303030"), BorderThickness = new Thickness(0,0,1,0), Padding = new Thickness(12,8), Child = panel };
            Grid.SetColumn(card, column); summary.Children.Add(card); return value;
        }
        var incomeValue = Metric("Recorded income", 0, "#FFFFFF"); incomeValue.Text = income.ToString("C2");
        var plannedValue = Metric("Planned spending", 1, "#FFFFFF");
        var availableValue = Metric("Unallocated income", 2, "#72C995");
        stack.Children.Add(summary);
        var usage = new TextBlock { FontSize = 12, Foreground = Brush("#A0A0A0") };
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Foreground = Brush("#22C55E"), Background = Brush("#383838") };
        var utilization = new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Brush("#FFFFFF") };
        var overview = new StackPanel { Spacing = 6, Children = { Heading("Monthly spending"), utilization, usage, progress } };
        stack.Children.Add(new Border { Background = Brush("#191919"), BorderBrush = Brush("#303030"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(14), Child = overview });
        decimal ReadLimit(TextBox input) => decimal.TryParse(input.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : 0m;
        void RefreshSummary()
        {
            decimal planned = _budgetInputs.Values.Sum(ReadLimit);
            plannedValue.Text = planned.ToString("C2"); availableValue.Text = (income - planned).ToString("C2");
            availableValue.Foreground = Brush(income >= planned ? "#72C995" : "#F08A8A");
            utilization.Text = planned > 0 ? (spent / planned).ToString("P0") + " used" : "No budget set";
            usage.Text = $"{spent:C2} spent / {planned:C2} planned";
            progress.Value = planned > 0 ? (double)Math.Clamp(spent / planned * 100m, 0m, 100m) : spent > 0 ? 100 : 0;
            progress.Foreground = Brush(spent > planned ? "#E05259" : "#22C55E");
        }
        stack.Children.Add(Heading("Category budgets"));
        var categoryGrid = new StackPanel { Spacing = 0 };
        stack.Children.Add(new Border { Background = Brush("#191919"), BorderBrush = Brush("#303030"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = categoryGrid });
        var columns = "1.3*,*,*,110";
        var tableHeader = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 14 };
        var labels = new[] { "Category", "Spent / remaining", "Usage", "Limit (CAD)" };
        for (int i = 0; i < labels.Length; i++) { var label = new TextBlock { Text = labels[i], FontSize = 12, Foreground = Brush("#A0A0A0") }; Grid.SetColumn(label, i); tableHeader.Children.Add(label); }
        categoryGrid.Children.Add(new Border { Background = Brush("#202020"), Padding = new Thickness(14,10), Child = tableHeader });
        var categories = SpendingCategories;
        foreach (var category in categories)
        {
            decimal actual = -rows.Where(t => t.Amount < 0 && string.Equals(CategoryName(t), category, StringComparison.OrdinalIgnoreCase)).Sum(t => t.Amount.GetValueOrDefault());
            var input = new TextBox { Text = _budgets.TryGetValue(category, out var limit) ? limit.ToString("0.00", CultureInfo.InvariantCulture) : "", Watermark = "CAD", Width = 94, FontSize = 13 };
            _budgetInputs[category] = input;
            var detail = new TextBlock { FontSize = 11, Foreground = Brush("#A0A0A0") };
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 7, Background = Brush("#383838"), Foreground = Brush(CategoryColor(category)) };
            var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center, Children = { new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = Brush(CategoryColor(category)), VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = category, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } } };
            detail.VerticalAlignment = VerticalAlignment.Center; detail.TextWrapping = TextWrapping.Wrap;
            bar.VerticalAlignment = VerticalAlignment.Center; bar.Height = 5;
            input.HorizontalAlignment = HorizontalAlignment.Right; input.Padding = new Thickness(8,5); input.Background = Brush("#242424"); input.BorderBrush = Brush("#383838");
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 14 };
            grid.Children.Add(name); Grid.SetColumn(detail,1); grid.Children.Add(detail); Grid.SetColumn(bar,2); grid.Children.Add(bar); Grid.SetColumn(input,3); grid.Children.Add(input);
            categoryGrid.Children.Add(new Border { BorderBrush = Brush("#303030"), BorderThickness = new Thickness(0,1,0,0), Padding = new Thickness(14,8), Child = grid });
            void UpdateRow()
            {
                decimal target = ReadLimit(input);
                detail.Text = target > 0 ? $"{actual:C2} spent · {Math.Abs(target - actual):C2} {(actual > target ? "over" : "left")}" : $"{actual:C2} spent · No limit";
                bar.Value = target > 0 ? (double)Math.Clamp(actual / target * 100m, 0m, 100m) : 0;
                bar.Foreground = Brush(target > 0 && actual > target ? "#E05259" : CategoryColor(category));
                RefreshSummary();
            }
            input.TextChanged += (_, _) => UpdateRow(); UpdateRow();
        }
        RefreshSummary();
        return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Background = Brush("#101010") };
    }

    private async void GenerateBudget_Click(object? sender, RoutedEventArgs e)
    {
        if (_budgetGenerating) return;
        if (!_chat.IsConnected) { StatusText.Text = "Configure the selected AI provider in Settings first."; return; }
        var cutoff = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var rows = _transactions.Where(t => t.Date.HasValue && t.Date.Value >= cutoff.AddMonths(-3) && t.Date.Value < cutoff && t.Amount.HasValue && !t.NeedsReview).ToList();
        if (!rows.Any(t => t.Amount > 0) || !rows.Any(t => t.Amount < 0)) { StatusText.Text = "Add completed-month income and expenses first."; return; }
        var months = rows.GroupBy(t => t.Date!.Value.ToString("yyyy-MM")).Select(g => new {
            month = g.Key, recordedIncome = g.Where(t => t.Amount > 0).Sum(t => t.Amount.GetValueOrDefault()),
            expenses = g.Where(t => t.Amount < 0).GroupBy(CategoryName).ToDictionary(c => c.Key, c => -c.Sum(t => t.Amount.GetValueOrDefault()))
        }).ToList();
        var categories = _budgetInputs.Keys.ToArray();
        var income = months.Average(m => m.recordedIncome);
        _budgetGenerating = true;
        if (sender is Button button) button.IsEnabled = false;
        StatusText.Text = "Generating budget…";
        try
        {
            var prompt = "Suggest an editable monthly CAD budget using only these recorded category totals. Income may include transfers and history may be incomplete. Prioritize essential expenses; do not assume savings, debts or obligations not provided. Return only a JSON object mapping allowed category names to nonnegative numeric limits, including zero if appropriate. Total must not exceed average recorded income. Allowed categories: " + JsonSerializer.Serialize(categories) + " Monthly totals: " + JsonSerializer.Serialize(months);
            var response = await _chat.SendPromptAsync(prompt);
            int start = response.IndexOf('{'), end = response.LastIndexOf('}');
            if (start < 0 || end <= start) throw new FormatException("Invalid budget response.");
            var result = JsonSerializer.Deserialize<Dictionary<string, decimal>>(response.Substring(start, end - start + 1));
            if (result == null || result.Count == 0 || result.Any(kv => kv.Value < 0 || !categories.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) || result.Sum(kv => kv.Value) > income) throw new FormatException("Budget exceeds recorded income or contains invalid categories.");
            if (PageTitleText.Text != "Auto Budget") return;
            foreach (var input in _budgetInputs)
            {
                var match = result.FirstOrDefault(kv => string.Equals(kv.Key, input.Key, StringComparison.OrdinalIgnoreCase));
                input.Value.Text = match.Value.ToString("0.00", CultureInfo.InvariantCulture);
            }
            StatusText.Text = "AI budget ready. Verify income and limits, then save.";
        }
        catch (Exception) { StatusText.Text = "Could not generate a valid budget. Existing saved limits are unchanged."; }
        finally { _budgetGenerating = false; if (sender is Button original) original.IsEnabled = true; }
    }

    private Control BuildTrendsPage()
    {
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(28, 20, 28, 28) };
        var rows = _transactions.Where(t => t.Date.HasValue && t.Amount.HasValue).ToList();
        var months = rows.GroupBy(t => new DateTime(t.Date!.Value.Year, t.Date.Value.Month, 1)).OrderBy(g => g.Key).Select(g => new {
            Month = g.Key, Income = g.Where(t => t.Amount > 0).Sum(t => t.Amount.GetValueOrDefault()), Spent = -g.Where(t => t.Amount < 0).Sum(t => t.Amount.GetValueOrDefault())
        }).ToList();
        var summary = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 10 };
        var income = months.Sum(m => m.Income); var spent = months.Sum(m => m.Spent);
        var cards = new[] { CardRow("Recorded income", income.ToString("C2")), CardRow("Recorded spending", spent.ToString("C2")), CardRow("Net cash flow", (income-spent).ToString("C2")) };
        for (int i = 0; i < cards.Length; i++) { Grid.SetColumn(cards[i], i); summary.Children.Add(cards[i]); }
        stack.Children.Add(summary);
        stack.Children.Add(Heading("Monthly cash flow"));
        var recent = months.TakeLast(12).ToList();
        decimal max = Math.Max(1m, recent.Select(m => Math.Max(m.Income, m.Spent)).DefaultIfEmpty(0m).Max());
        foreach (var m in recent.AsEnumerable().Reverse())
        {
            var panel = new StackPanel { Spacing = 5 };
            panel.Children.Add(Heading(m.Month.ToString("MMM yyyy")));
            foreach (var item in new[] { ("Income", m.Income, "#22C55E"), ("Expenses", m.Spent, "#F05259") })
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("85,*,110"), ColumnSpacing = 10 };
                row.Children.Add(new TextBlock { Text = item.Item1, Foreground = Brush("#A0A0A0") });
                var bar = new Grid { ColumnDefinitions = new ColumnDefinitions() };
                bar.ColumnDefinitions.Add(new ColumnDefinition(new GridLength((double)(item.Item2 / max), GridUnitType.Star)));
                bar.ColumnDefinitions.Add(new ColumnDefinition(new GridLength((double)(1m-item.Item2 / max), GridUnitType.Star)));
                bar.Children.Add(new Border { Background = Brush(item.Item3), Height = 8, CornerRadius = new CornerRadius(2) });
                Grid.SetColumn(bar, 1); row.Children.Add(bar);
                var value = new TextBlock { Text = item.Item2.ToString("C2"), HorizontalAlignment = HorizontalAlignment.Right }; Grid.SetColumn(value, 2); row.Children.Add(value); panel.Children.Add(row);
            }
            stack.Children.Add(new Border { Background = Brush("#191919"), Padding = new Thickness(12), Child = panel });
        }
        if (recent.Count == 0) stack.Children.Add(CardRow("No monthly data", ""));
        var completed = months.Where(m => m.Month < new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)).TakeLast(3).ToList();
        stack.Children.Add(CardRow("Next-month spending estimate", completed.Count >= 2 ? completed.Average(m => m.Spent).ToString("C2") + " · historical average" : "Insufficient history"));
        stack.Children.Add(Heading("Likely recurring payments"));
        var recurring = FindRecurringPayments();
        if (recurring.Count == 0) stack.Children.Add(CardRow("No recurring payments detected", ""));
        foreach (var item in recurring) stack.Children.Add(CardRow(item.Merchant, $"{item.Amount:C2} · {item.Frequency}"));
        return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Background = Brush("#101010") };
    }

    private void SaveBudgets_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var item in _budgetInputs)
        {
            if (string.IsNullOrWhiteSpace(item.Value.Text)) { _budgets.Remove(item.Key); continue; }
            if (!decimal.TryParse(item.Value.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) || amount < 0)
            { StatusText.Text = $"Enter a valid non-negative budget for {item.Key}."; return; }
            _budgets[item.Key] = amount;
        }
        Directory.CreateDirectory(_dataDirectory);
        File.WriteAllText(BudgetsFile, JsonSerializer.Serialize(_budgets, new JsonSerializerOptions { WriteIndented = true }));
        StatusText.Text = "Monthly budgets saved.";
        NavigateToRefresh("Budgets");
    }

    private void NavigateToRefresh(string page) => AlternatePageHost.Content = BuildPage(page);

    private void LoadBudgets()
    {
        try { if (File.Exists(BudgetsFile)) { var data = JsonSerializer.Deserialize<Dictionary<string, decimal>>(File.ReadAllText(BudgetsFile)); if (data != null) foreach (var x in data) _budgets[x.Key] = x.Value; } } catch { }
    }

    private (string Name, decimal Target, decimal Saved) LoadGoal()
    {
        try { if (File.Exists(GoalFile)) { using var d = JsonDocument.Parse(File.ReadAllText(GoalFile)); return (d.RootElement.GetProperty("Name").GetString() ?? "My savings goal", d.RootElement.GetProperty("Target").GetDecimal(), d.RootElement.GetProperty("Saved").GetDecimal()); } } catch { }
        return ("My savings goal", 0m, 0m);
    }

    private void SaveGoal(string? name, string targetText, string savedText)
    {
        if (!decimal.TryParse(targetText, NumberStyles.Number, CultureInfo.InvariantCulture, out var target) || target <= 0 ||
            !decimal.TryParse(savedText, NumberStyles.Number, CultureInfo.InvariantCulture, out var saved) || saved < 0)
        { StatusText.Text = "Enter a target greater than zero and a saved amount of zero or more."; return; }
        Directory.CreateDirectory(_dataDirectory);
        File.WriteAllText(GoalFile, JsonSerializer.Serialize(new { Name = string.IsNullOrWhiteSpace(name) ? "My savings goal" : name.Trim(), Target = target, Saved = saved }, new JsonSerializerOptions { WriteIndented = true }));
        StatusText.Text = "Savings goal saved.";
        NavigateToRefresh("Goals");
    }

    private sealed record RecurringCandidate(string Merchant, decimal Amount, string Frequency, int Count);
    private List<RecurringCandidate> FindRecurringPayments()
    {
        return ValidHistory().Where(t => t.Amount < 0 && t.Date.HasValue && !string.IsNullOrWhiteSpace(t.Description))
            .GroupBy(t => new string(t.Description.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()))
            .Where(g => g.Count() >= 2).Select(g =>
            {
                var rows = g.OrderBy(t => t.Date).ToList();
                var intervals = rows.Zip(rows.Skip(1), (a, b) => (b.Date!.Value - a.Date!.Value).TotalDays).ToList();
                double days = intervals.Count == 0 ? 0 : intervals.Average();
                string frequency = days is >= 6 and <= 8 ? "Weekly" : days is >= 12 and <= 16 ? "Every 2 weeks" : days is >= 25 and <= 35 ? "Monthly" : days is >= 80 and <= 100 ? "Every 3 months" : "";
                var amounts = rows.Select(t => Math.Abs(t.Amount.GetValueOrDefault())).ToList();
                decimal avg = amounts.Average();
                bool similar = amounts.Max() - amounts.Min() <= Math.Max(3m, avg * 0.15m);
                bool recent = (DateTime.Today - rows[^1].Date!.Value).TotalDays <= Math.Max(45, days * 1.8);
                return new RecurringCandidate(rows[^1].Description, avg, similar && recent ? frequency : "", rows.Count);
            }).Where(x => x.Frequency.Length > 0).OrderByDescending(x => x.Amount).ToList();
    }

    private static Control CardRow(string title, string detail, string? extra = null)
    {
        var panel = new StackPanel { Spacing = 7 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Brush("#FFFFFF") });
        if (!string.IsNullOrWhiteSpace(detail)) panel.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = Brush("#A0A0A0"), TextWrapping = TextWrapping.Wrap });
        return new Border { Background = Brush("#191919"), BorderBrush = Brush("#383838"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(16), Child = panel };
    }

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Brush("#FFFFFF"), Margin = new Thickness(0, 2, 0, 2) };
    private static Control Field(string label, string placeholder)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = Brush("#A0A0A0") });
        panel.Children.Add(new TextBox { Watermark = placeholder, Background = Brush("#303030"), Foreground = Brush("#FFFFFF"), BorderBrush = Brush("#383838"), Padding = new Thickness(10, 8) });
        return panel;
    }
    private static Button ActionButton(string text, EventHandler<RoutedEventArgs> action)
    {
        var button = new Button { Content = text, Padding = new Thickness(13, 9), Background = Brush("#303030"), Foreground = Brush("#EDEDEF"), BorderBrush = Brush("#383838") };
        button.Click += action;
        return button;
    }

    private bool _quickAddIsIncome;

    private void ExpenseMode_Click(object? sender, RoutedEventArgs e) => SetQuickAddMode(false);
    private void IncomeMode_Click(object? sender, RoutedEventArgs e) => SetQuickAddMode(true);

    private void SetQuickAddMode(bool income)
    {
        _quickAddIsIncome = income;
        ExpenseModeButton.Background = Brush(income ? "Transparent" : "#252A30");
        ExpenseModeButton.BorderBrush = Brush(income ? "Transparent" : "#343941");
        IncomeModeButton.Background = Brush(income ? "#252A30" : "Transparent");
        IncomeModeButton.BorderBrush = Brush(income ? "#343941" : "Transparent");
    }

    private void AddTransaction_Click(object? sender, RoutedEventArgs e)
    {
        string description = ShopCompanyBox.Text?.Trim() ?? "";
        if (description.Length == 0) { StatusText.Text = "Enter a shop or company name."; ShopCompanyBox.Focus(); return; }
        if (!decimal.TryParse(QuickAmountBox.Text, NumberStyles.Number | NumberStyles.AllowCurrencySymbol, CultureInfo.GetCultureInfo("en-CA"), out decimal amount) || amount <= 0)
        { StatusText.Text = "Enter a valid amount greater than $0.00."; QuickAmountBox.Focus(); return; }
        DateTime date = QuickDatePicker.SelectedDate?.Date ?? DateTime.Today;
        decimal signedAmount = _quickAddIsIncome ? amount : -amount;
        _transactions.Add(new Transaction { Date = date, Description = description, Amount = signedAmount, Category = Categorize(description, signedAmount) });
        SaveTransactions();
        ShopCompanyBox.Text = ""; QuickAmountBox.Text = ""; QuickDatePicker.SelectedDate = DateTime.Today;
        RefreshList();
        if (AlternatePageHost.IsVisible) AlternatePageHost.Content = BuildTransactionsPage();
        StatusText.Text = $"Added {(_quickAddIsIncome ? "income" : "expense")} of {amount:C2}.";
    }

    private async void ExportCsv_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export FinanceTracker transactions",
                SuggestedFileName = "FinanceTracker-transactions.csv",
                FileTypeChoices = new[] { new FilePickerFileType("CSV files") { Patterns = new[] { "*.csv" } } }
            });
            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            await writer.WriteLineAsync("Date,Description,Amount,Currency,Category,NeedsReview");
            foreach (var t in _transactions.OrderBy(x => x.Date ?? DateTime.MinValue))
            {
                string Escape(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
                await writer.WriteLineAsync($"{t.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""},{Escape(t.Description)},{t.Amount?.ToString("0.00", CultureInfo.InvariantCulture) ?? ""},CAD,{Escape(t.Category)},{t.NeedsReview}");
            }
            StatusText.Text = $"Exported {_transactions.Count} transactions.";
        }
        catch (Exception ex) { StatusText.Text = "Export failed: " + ex.Message; }
    }


    private void PreviousMonth_Click(object? sender, RoutedEventArgs e) => ShiftSelectedMonth(-1);
    private void NextMonth_Click(object? sender, RoutedEventArgs e) => ShiftSelectedMonth(1);
    private void ShiftSelectedMonth(int delta)
    {
        if (!DateTime.TryParseExact(_selectedMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month)) month = DateTime.Today;
        _selectedMonth = month.AddMonths(delta).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        RefreshDashboard();
    }

    private async void ConnectChatGPT_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Opening ChatGPT sign-in…";
            await _chat.ConnectAsync();
            RefreshChatGPTConnectionUi();
            StatusText.Text = "ChatGPT connected.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "ChatGPT connection failed: " + ex.Message;
        }
    }

    private void RefreshChatGPTConnectionUi()
    {
        if (ConnectionStatus is not null) ConnectionStatus.Text = _chat.Status;
        if (DisconnectChatGPTButton is not null) DisconnectChatGPTButton.IsVisible = _chat.IsConnected;
    }

    private void DisconnectChatGPT_Click(object? sender, RoutedEventArgs e)
    {
        _chat.Disconnect();
        RefreshChatGPTConnectionUi();
        StatusText.Text = "Signed out of ChatGPT. You can connect again whenever you want.";
    }

    private async void ImportCsv_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose TD EasyWeb CSV",
            AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType("CSV files") { Patterns = new[] { "*.csv" } } }
        });
        int added = 0;
        foreach (var file in files)
        {
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var lines = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(line);

            bool hasHeader = lines.Count > 0 &&
                lines[0].Contains("date", StringComparison.OrdinalIgnoreCase) &&
                lines[0].Contains("description", StringComparison.OrdinalIgnoreCase);
            int start = hasHeader ? 1 : 0;
            for (int i = start; i < lines.Count; i++)
            {
                var fields = ParseCsvLine(lines[i]);
                if (fields.Count < 2) continue; // Ignore blank/preamble lines, but retain transaction-like rows for review.
                try
                {
                    DateTime date;
                    string description;
                    decimal? amount;
                    if (hasHeader)
                    {
                        var headers = ParseCsvLine(lines[0]);
                        int di = FindHeader(headers, "date");
                        int ti = FindHeader(headers, "description");
                        int ai = FindHeader(headers, "amount");
                        int debitIndex = FindHeader(headers, "debit");
                        int creditIndex = FindHeader(headers, "credit");
                        if (di < 0 || ti < 0 || (ai < 0 && debitIndex < 0 && creditIndex < 0))
                            throw new FormatException("CSV needs date, description and amount or debit/credit columns.");
                        if (!DateTime.TryParse(fields[di], CultureInfo.GetCultureInfo("en-CA"), DateTimeStyles.None, out date) &&
                            !DateTime.TryParse(fields[di], CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                            throw new FormatException("Date is not recognized.");
                        description = ti < fields.Count ? fields[ti].Trim() : "";
                        if (ai >= 0)
                        {
                            if (ai >= fields.Count || !decimal.TryParse(fields[ai], NumberStyles.Number | NumberStyles.AllowCurrencySymbol | NumberStyles.AllowParentheses, CultureInfo.GetCultureInfo("en-CA"), out var parsedAmount))
                                throw new FormatException("Amount is missing or invalid.");
                            amount = parsedAmount;
                        }
                        else
                        {
                            decimal debit = debitIndex >= 0 && debitIndex < fields.Count ? ParseMoney(fields[debitIndex]) : 0m;
                            decimal credit = creditIndex >= 0 && creditIndex < fields.Count ? ParseMoney(fields[creditIndex]) : 0m;
                            amount = debit != 0m ? -Math.Abs(debit) : credit != 0m ? Math.Abs(credit) : null;
                        }
                    }
                    else
                    {
                        // TD EasyWeb five-column export: date, description, debit, credit, running balance.
                        if (!DateTime.TryParse(fields[0], CultureInfo.GetCultureInfo("en-CA"), DateTimeStyles.None, out date) && !DateTime.TryParse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) throw new FormatException("Date is not recognized.");
                        description = fields[1].Trim();
                        decimal debit = ParseMoney(fields[2]);
                        decimal credit = ParseMoney(fields[3]);
                        amount = debit != 0 ? -Math.Abs(debit) : credit != 0 ? Math.Abs(credit) : null;
                    }
                    bool review = string.IsNullOrWhiteSpace(description) || amount is null || date == default;
                    if (string.IsNullOrWhiteSpace(description)) description = "UNKNOWN MERCHANT";
                    _transactions.Add(new Transaction
                    {
                        Date = date == default ? null : date,
                        Description = description,
                        Amount = amount,
                        NeedsReview = review,
                        // Category can still be identified from the merchant even if OCR missed
                        // the amount/date. The review flag remains separate from categorization.
                        Category = Categorize(description, amount ?? -1m)
                    });
                    added++;
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"Row {i + 1} in {file.Name} needs checking: {ex.Message}";
                }
            }
        }
        SaveTransactions();
        RefreshList();
        if (AlternatePageHost.IsVisible) AlternatePageHost.Content = BuildTransactionsPage();
        int reviewCount = _transactions.Count(t => t.NeedsReview);
        StatusText.Text = $"Imported {added} CSV transaction(s). {reviewCount} transaction(s) need review.";
    }

    private async void ImportImages_Click(object? sender, RoutedEventArgs e)
    {
        if (!_chat.IsConnected)
        {
            StatusText.Text = "Connect ChatGPT first to read transaction screenshots.";
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose TD transaction screenshots",
            AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp" } } }
        });
        int added = 0;
        foreach (var file in files)
        {
            var ext = IOPath.GetExtension(file.Name);
            var temp = IOPath.Combine(IOPath.GetTempPath(), Guid.NewGuid().ToString("N") + ext);
            try
            {
                await using (var input = await file.OpenReadAsync())
                await using (var output = File.Create(temp))
                    await input.CopyToAsync(output);

                const string prompt = """
You are accurately transcribing TD Canada Trust mobile transaction-history screenshots.
Extract EVERY visible transaction row. Merchant is the bold text on the left. The larger amount on the right on the same row is the transaction amount. The smaller number below it is the running balance and MUST NOT be used as the transaction amount.
A date heading applies only to rows below it until the next date heading. Rows above the first visible date heading must have date:null; never guess.
Keep repeated transactions as separate rows. Copy merchant text exactly, preserve signs and cents. Purchases are negative; green deposits/e-transfers are positive.
Do not omit partially readable rows: return readable fields and null for uncertain fields. Never invent a date or amount.
Return JSON only:
{"transactions":[{"date":"2026-09-18","description":"SQ *MARUGAME UD _F","amount":-20.87}],"unreadable_rows":0}
Use YYYY-MM-DD or null for date; number or null for amount.
""";
                var raw = await _chat.SendPromptWithImageAndWebSearchAsync(prompt, temp);
                int first = raw.IndexOf('{'), last = raw.LastIndexOf('}');
                if (first < 0 || last <= first) throw new FormatException("AI returned no transaction JSON.");
                using var doc = JsonDocument.Parse(raw.Substring(first, last - first + 1));
                foreach (var row in doc.RootElement.GetProperty("transactions").EnumerateArray())
                {
                    string description = row.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                    DateTime? date = null;
                    if (row.TryGetProperty("date", out var dt) && dt.ValueKind == JsonValueKind.String &&
                        DateTime.TryParse(dt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                        date = parsed;
                    decimal? amount = null;
                    if (row.TryGetProperty("amount", out var am) && am.ValueKind == JsonValueKind.Number && am.TryGetDecimal(out var value))
                        amount = value;
                    if (string.IsNullOrWhiteSpace(description) && amount is null) continue;
                    bool review = date is null || amount is null || string.IsNullOrWhiteSpace(description);
                    if (string.IsNullOrWhiteSpace(description)) description = "UNKNOWN MERCHANT";
                    _transactions.Add(new Transaction
                    {
                        Date = date, Description = description, Amount = amount,
                        NeedsReview = review,
                        // Category can still be identified from the merchant even if OCR missed
                        // the amount/date. The review flag remains separate from categorization.
                        Category = Categorize(description, amount ?? -1m)
                    });
                    added++;
                }
            }
            catch (Exception ex) { StatusText.Text = $"Could not read {file.Name}: {ex.Message}"; }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        SaveTransactions();
        RefreshList();
        if (AlternatePageHost.IsVisible) AlternatePageHost.Content = BuildTransactionsPage();
        StatusText.Text = $"Extracted {added} screenshot transaction(s). Check rows marked Needs review.";
    }

    private static decimal ParseMoney(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        return decimal.Parse(value.Replace("$", "").Replace(",", "").Trim(),
            NumberStyles.Number | NumberStyles.AllowParentheses, CultureInfo.InvariantCulture);
    }

    private static int FindHeader(List<string> headers, string name) =>
        headers.FindIndex(x => x.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (c == ',' && !quoted) { result.Add(field.ToString()); field.Clear(); }
            else field.Append(c);
        }
        result.Add(field.ToString());
        return result;
    }

    private static string Categorize(string description, decimal amount)
    {
        // Normalize common bank/payment-processor prefixes before matching the actual merchant.
        string d = (description ?? string.Empty).ToUpperInvariant();
        d = System.Text.RegularExpressions.Regex.Replace(d, @"\b(SQ|TST|POS|PURCHASE)\s*\*\s*", " ");
        d = System.Text.RegularExpressions.Regex.Replace(d, @"[^A-Z0-9]+", " ").Trim();

        if (amount > 0)
        {
            if (d.Contains("REFUND") || d.Contains("REVERSAL") || d.Contains("RETURN")) return "Refunds";
            return "Income";
        }

        // Food and drink merchants, including delivery platforms and restaurant descriptors.
        if (ContainsAny(d, "UBER EATS", "DOORDASH", "SKIP THE DISHES", "SKIPTHEDISHES", "TIM HORTONS", "STARBUCKS", "MCDONALD", "MCDONALDS", "MARUGAME", "HEYTEA", "KREAM RICHMOND", "BBQ HOUSE", "MOCHI LAB", "AJISEN", "RAMEN", "PHO ", "RESTAURANT", "CAFE", "COFFEE", "BAKERY", "BUBBLE TEA", "BOBA", "ESPRESSO"))
            return "Restaurants";

        // Grocery retailers and supermarkets are kept separate from general shopping.
        if (ContainsAny(d, "T AND T", "T T SUPERMARKET", "SUPERMARKET", "GROCERY", "NO FRILLS", "FOOD BASICS", "FRESHCO", "FRESH CO", "METRO", "LOBLAWS", "WHOLE FOODS", "WALMART GROCERY"))
            return "Groceries";

        if (ContainsAny(d, "UBER CANADA", "UBER TRIP", "UBER DIRECT", "UBERDIRECT", "LYFT", "PRESTO", "GO TRANSIT", "YORK REGION TRANSIT", "TTC", "SHELL", "PETRO CANADA", "PETROCAN", "ESSO", "CANADIAN TIRE GAS", "PARKING", "407 ETR"))
            return "Transportation";

        if (ContainsAny(d, "APPLE COM BILL", "APPLE.COM", "APPLE SERVICES", "MICROSOFT", "GOOGLE *", "GOOGLE ONE", "NETFLIX", "SPOTIFY", "ICLOUD", "ADOBE", "SUBSCRIPTION", "BILL PAYMENT", "PHONE BILL", "ROGERS", "BELL CANADA", "TELUS"))
            return "Bills";

        if (ContainsAny(d, "PETSMART", "PET VALU", "CANADIAN TIRE", "COSTCO", "WALMART", "AMAZON", "STAPLES", "SPORT CHEK", "SHOPPERS DRUG MART", "BEST BUY", "THE BEST SHOP", "WINNERS", "HOME DEPOT", "IKEA", "DOLLARAMA"))
            return "Shopping";

        if (ContainsAny(d, "E TRANSFER", "INTERAC TRANSFER", "PAYROLL", "DIRECT DEPOSIT", "INTEREST CREDIT"))
            return "Income";

        return "Other";
    }

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private void ReclassifyExistingTransactions()
    {
        bool changed = false;
        foreach (var transaction in _transactions)
        {
            // A complete transaction should never keep an old generic/review category.
            if (transaction.Amount.HasValue && transaction.Date.HasValue && !string.IsNullOrWhiteSpace(transaction.Description))
            {
                string category = Categorize(transaction.Description, transaction.Amount.Value);
                if (!string.Equals(transaction.Category, category, StringComparison.OrdinalIgnoreCase))
                {
                    transaction.Category = category;
                    changed = true;
                }
                if (transaction.NeedsReview)
                {
                    transaction.NeedsReview = false;
                    changed = true;
                }
            }
            else
            {
                // Keep incomplete rows visible for correction, but still classify known merchants.
                string inferredCategory = Categorize(transaction.Description, transaction.Amount ?? -1m);
                if (!string.Equals(transaction.Category, inferredCategory, StringComparison.OrdinalIgnoreCase))
                {
                    transaction.Category = inferredCategory;
                    changed = true;
                }
                if (!transaction.NeedsReview)
                {
                    transaction.NeedsReview = true;
                    changed = true;
                }
            }
        }
        if (changed) SaveTransactions();
    }

    private void TransactionSearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_uiReady) RefreshList();
    }

    private void RefreshList()
    {
        string query = TransactionSearchBox?.Text?.Trim() ?? "";
        var visibleTransactions = _transactions
            .Where(t => query.Length == 0 ||
                t.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.AmountLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.DateLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Date ?? DateTime.MinValue).ToList();
        TransactionList.ItemsSource = null;
        TransactionList.ItemsSource = visibleTransactions;
        // Look up genuine merchant/site icons online and cache them locally for future launches.
        _ = MerchantLogoService.ResolveForTransactionsAsync(_transactions);
        TransactionCountText.Text = query.Length == 0 ? _transactions.Count.ToString(CultureInfo.InvariantCulture) : $"{visibleTransactions.Count} / {_transactions.Count}";
        EmptyTransactionsText.IsVisible = visibleTransactions.Count == 0;
        decimal income = _transactions.Where(t => t.Amount > 0).Sum(t => t.Amount!.Value);
        decimal expenses = -_transactions.Where(t => t.Amount < 0).Sum(t => t.Amount!.Value);
        StatusText.Text = $"{_transactions.Count} transactions loaded · Income {income:C2} · Expenses {expenses:C2}";
        RefreshDashboard();
        var currentMonth = DateTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        decimal monthIncome = _transactions.Where(t => t.Date?.ToString("yyyy-MM", CultureInfo.InvariantCulture) == currentMonth && t.Amount > 0).Sum(t => t.Amount.GetValueOrDefault());
        decimal monthSpent = -_transactions.Where(t => t.Date?.ToString("yyyy-MM", CultureInfo.InvariantCulture) == currentMonth && t.Amount < 0).Sum(t => t.Amount.GetValueOrDefault());
        QuickAddNetText.Text = $"Net this month: {(monthIncome-monthSpent):C2}";
        QuickAddSpentText.Text = $"Spent this month: {monthSpent:C2}";
    }



    private void RefreshDashboard()
    {
        var dated = _transactions.Where(t => t.Date.HasValue && t.Amount.HasValue).ToList();
        var months = dated.Select(t => t.Date!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .Distinct().OrderByDescending(x => x).ToList();

        // Keep the report selector tied to real imported data. Prefer the latest month
        // containing transactions when the previous selection has no matching records.
        if (months.Count > 0 && !months.Contains(_selectedMonth))
            _selectedMonth = months[0];


        if (months.Count == 0)
        {
            HeaderIncomeText.Text = "$0.00"; HeaderExpensesText.Text = "$0.00";
            HeaderIncomeText.Foreground = Brush("#FFFFFF");
            HeaderExpensesText.Foreground = Brush("#FFFFFF");
            HeaderNetText.Text = "$0.00"; HeaderSavingsRateText.Text = "—";
            ToolbarChangeText.Text = "";
            SelectedMonthSpentText.Text = "$0.00";
            SelectedMonthText.Text = "No transaction month";
            ChartEmptyText.IsVisible = true;
            SpendingChartCanvas.Children.Clear();
            DrawCategoryScreener();
            return;
        }

        var dash = AnalyticsEngine.GetDashboard(_transactions, _selectedMonth);
        HeaderIncomeText.Text = dash.Income.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));
        HeaderExpensesText.Text = dash.Expenses.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));
        HeaderIncomeText.Foreground = Brush(dash.Income > 0m ? "#22C55E" : "#FFFFFF");
        HeaderExpensesText.Foreground = Brush(dash.Expenses > 0m ? "#F05259" : "#FFFFFF");
        HeaderNetText.Text = dash.Net.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));
        HeaderSavingsRateText.Text = dash.Income > 0m ? dash.SavingsRate.ToString("P1", CultureInfo.GetCultureInfo("en-CA")) : "—";

        // Retain the spending comparison in the chart toolbar.
        var selectedMonthDate = DateTime.ParseExact(_selectedMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var previousKey = selectedMonthDate.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var previousRows = dated.Where(t => t.Date!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture) == previousKey).ToList();
        decimal previousExpenses = -previousRows.Where(t => t.Amount < 0).Sum(t => t.Amount.GetValueOrDefault());
        static string CompareCaption(decimal current, decimal previous)
        {
            if (previous == 0m) return current == 0m ? "0.0% vs previous month" : "New vs previous month";
            decimal change = (current - previous) / Math.Abs(previous) * 100m;
            return $"{(change >= 0 ? "+" : "")}{change:0.0}% vs previous month";
        }
        ToolbarChangeText.Text = CompareCaption(dash.Expenses, previousExpenses);
        ToolbarChangeText.Foreground = Brush(dash.Expenses <= previousExpenses ? "#22C55E" : "#E05260");

        var selectedDate = DateTime.ParseExact(_selectedMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        SelectedMonthText.Text = selectedDate.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("en-CA"));
        SelectedMonthSpentText.Text = dash.Expenses.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));
        DrawSpendingChart(selectedDate);
        DrawCategoryScreener();
    }

    private void DrawSpendingChart(DateTime month)
    {
        SpendingChartCanvas.Children.Clear();
        ChartEmptyText.IsVisible = false;

        // Compare cumulative daily expenses for the selected month with the previous month.
        var datedExpenses = _transactions
            .Where(t => t.Date.HasValue && t.Amount.HasValue && t.Amount.Value < 0)
            .ToList();

        int daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
        DateTime previousMonth = month.AddMonths(-1);
        int previousDays = DateTime.DaysInMonth(previousMonth.Year, previousMonth.Month);

        decimal[] BuildCumulative(DateTime targetMonth, int days)
        {
            var dailyAmounts = datedExpenses
                .Where(t => t.Date!.Value.Year == targetMonth.Year && t.Date.Value.Month == targetMonth.Month)
                .GroupBy(t => t.Date!.Value.Day)
                .ToDictionary(g => g.Key, g => -g.Sum(t => t.Amount!.Value));
            var values = new decimal[days];
            decimal runningTotal = 0m;
            for (int day = 1; day <= days; day++)
            {
                if (dailyAmounts.TryGetValue(day, out var amount)) runningTotal += amount;
                values[day - 1] = runningTotal;
            }
            return values;
        }

        var currentCumulative = BuildCumulative(month, daysInMonth);
        var previousCumulative = BuildCumulative(previousMonth, previousDays);
        var currentDaily = datedExpenses
            .Where(t => t.Date!.Value.Year == month.Year && t.Date.Value.Month == month.Month)
            .GroupBy(t => t.Date!.Value.Day)
            .ToDictionary(g => g.Key, g => -g.Sum(t => t.Amount!.Value));
        int lastCurrentDay = month.Year == DateTime.Today.Year && month.Month == DateTime.Today.Month ? DateTime.Today.Day : (month < DateTime.Today ? daysInMonth : (currentDaily.Count > 0 ? currentDaily.Keys.Max() : 1));
        decimal currentTotal = currentCumulative[^1];
        decimal previousTotal = previousCumulative[^1];

        double canvasWidth = SpendingChartCanvas.Bounds.Width;
        double canvasHeight = SpendingChartCanvas.Bounds.Height;
        if (canvasWidth < 300) canvasWidth = 760;
        if (canvasHeight < 240) canvasHeight = 520;

        // Keep only the space needed for the legend, total label, axis labels and date range.
        // The plotting rectangle then expands to use almost the entire chart panel height.
        double top = Math.Clamp(canvasHeight * 0.16, 65, 105);
        double bottom = Math.Clamp(canvasHeight * 0.085, 32, 44);
        const double left = 8, right = 66;
        double plotLeft = left;
        double plotRight = Math.Max(plotLeft + 220, canvasWidth - right);
        double plotTop = top;
        double plotBottom = Math.Max(plotTop + 120, canvasHeight - bottom);
        double plotWidth = plotRight - plotLeft;
        double plotHeight = plotBottom - plotTop;

        // Use one shared vertical scale so the two months can be compared honestly.
        decimal rawMax = Math.Max(1m, Math.Max(currentTotal, previousTotal));
        // Match the reference's four evenly spaced CAD levels and keep the full-month
        // comparison readable even when the selected month has only a small total.
        const decimal step = 500m;
        decimal max = Math.Max(1500m, Math.Ceiling(rawMax / step) * step);
        double X(int day) => plotLeft + (day - 1) * plotWidth / Math.Max(1, daysInMonth - 1);
        double Y(decimal value) => plotBottom - (double)(value / max) * plotHeight;
        decimal PreviousAtSelectedDay(int day) => previousCumulative[Math.Min(Math.Max(day, 1), previousDays) - 1];

        // Legend: solid green is this month; dashed grey is last month.
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        legend.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Brush("#22C55E"), VerticalAlignment = VerticalAlignment.Center });
        legend.Children.Add(new TextBlock { Text = "This month", FontSize = 11, Foreground = Brush("#A0A0A0"), VerticalAlignment = VerticalAlignment.Center });
        var dash = new Canvas { Width = 18, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        for (double x = 0; x < 18; x += 6)
            dash.Children.Add(new Line { StartPoint = new Avalonia.Point(x, 4), EndPoint = new Avalonia.Point(x + 3, 4), Stroke = Brush("#A0A0A0"), StrokeThickness = 1.5 });
        legend.Children.Add(dash);
        legend.Children.Add(new TextBlock { Text = "Last month", FontSize = 11, Foreground = Brush("#A0A0A0"), VerticalAlignment = VerticalAlignment.Center });
        Canvas.SetLeft(legend, 8);
        Canvas.SetTop(legend, 4);
        SpendingChartCanvas.Children.Add(legend);

        var totalText = new TextBlock { Text = $"Total {currentTotal.ToString("C2", CultureInfo.GetCultureInfo("en-CA"))}", FontSize = 11, FontWeight = Avalonia.Media.FontWeight.SemiBold, Foreground = Brush("#22C55E") };
        totalText.Measure(new Avalonia.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(totalText, Math.Max(plotLeft, X(lastCurrentDay) - totalText.DesiredSize.Width / 2));
        Canvas.SetTop(totalText, Math.Max(20, top - 28)); SpendingChartCanvas.Children.Add(totalText);

        // Horizontal amount grid and right-side CAD labels.
        for (int i = 0; i <= 3; i++)
        {
            double y = plotTop + i * plotHeight / 3;
            SpendingChartCanvas.Children.Add(new Line { StartPoint = new Avalonia.Point(plotLeft, y), EndPoint = new Avalonia.Point(plotRight, y), Stroke = Brush("#292929"), StrokeThickness = 1 });
            decimal tickValue = max * (3 - i) / 3m;
            string tickLabel = tickValue >= 1000m
                ? "$" + (tickValue / 1000m).ToString(tickValue % 1000m == 0 ? "0" : "0.#", CultureInfo.InvariantCulture) + "K"
                : tickValue.ToString("$0", CultureInfo.InvariantCulture);
            var tick = new TextBlock { Text = tickLabel, FontSize = 12, Foreground = Brush("#A0A0A0"), Width = right - 8 };
            Canvas.SetLeft(tick, plotRight + 8); Canvas.SetTop(tick, y - 8); SpendingChartCanvas.Children.Add(tick);
        }

        // Fine daily gridlines improve reading without overcrowding the day labels.
        for (int day = 1; day <= daysInMonth; day++)
        {
            double x = X(day);
            SpendingChartCanvas.Children.Add(new Line
            {
                StartPoint = new Avalonia.Point(x, plotTop), EndPoint = new Avalonia.Point(x, plotBottom),
                Stroke = Brush(day % 2 == 1 || day == 1 || day == daysInMonth ? "#292929" : "#1C1C1C"),
                StrokeThickness = day % 2 == 1 || day == 1 || day == daysInMonth ? 1 : .65
            });
            if (day == 1 || day % 2 == 1 || day == daysInMonth)
            {
                var label = new TextBlock { Text = day.ToString(CultureInfo.InvariantCulture), FontSize = 10, Foreground = Brush("#A0A0A0"), Width = 24, TextAlignment = Avalonia.Media.TextAlignment.Center };
                Canvas.SetLeft(label, x - 12); Canvas.SetTop(label, plotBottom + 10); SpendingChartCanvas.Children.Add(label);
            }
        }

        // Last month's full cumulative curve, mapped by day number and held at its final value
        // when the previous month is shorter (for example, February versus March).
        for (int day = 1; day < daysInMonth; day++)
        {
            double x1 = X(day), x2 = X(day + 1);
            double y1 = Y(PreviousAtSelectedDay(day)), y2 = Y(PreviousAtSelectedDay(day + 1));
            double dx = x2 - x1, dy = y2 - y1;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.1) continue;
            const double dashLength = 6, gapLength = 5;
            for (double offset = 0; offset < length; offset += dashLength + gapLength)
            {
                double end = Math.Min(offset + dashLength, length);
                var a = new Avalonia.Point(x1 + dx * offset / length, y1 + dy * offset / length);
                var b = new Avalonia.Point(x1 + dx * end / length, y1 + dy * end / length);
                SpendingChartCanvas.Children.Add(new Line { StartPoint = a, EndPoint = b, Stroke = Brush("#A0A0A0"), StrokeThickness = 1.5, Opacity = .8 });
            }
        }

        // Current month filled area and solid cumulative line stop at the latest expense date.
        var areaPoints = new Avalonia.Collections.AvaloniaList<Avalonia.Point> { new(X(1), plotBottom) };
        for (int day = 1; day <= lastCurrentDay; day++) areaPoints.Add(new Avalonia.Point(X(day), Y(currentCumulative[day - 1])));
        areaPoints.Add(new Avalonia.Point(X(lastCurrentDay), plotBottom));
        SpendingChartCanvas.Children.Add(new Polygon { Points = areaPoints, Fill = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = new GradientStops { new GradientStop(Color.Parse("#8822C55E"), 0), new GradientStop(Color.Parse("#0522C55E"), 1) } } });

        for (int day = 1; day < lastCurrentDay; day++)
            SpendingChartCanvas.Children.Add(new Line
            {
                StartPoint = new Avalonia.Point(X(day), Y(currentCumulative[day - 1])),
                EndPoint = new Avalonia.Point(X(day + 1), Y(currentCumulative[day])),
                Stroke = Brush("#22C55E"), StrokeThickness = 2.4
            });

        foreach (int day in currentDaily.Keys.OrderBy(d => d))
        {
            var dot = new Ellipse { Width = 7, Height = 7, Fill = Brush("#22C55E"), Stroke = Brush("#101010"), StrokeThickness = 1 };
            Canvas.SetLeft(dot, X(day) - 3.5); Canvas.SetTop(dot, Y(currentCumulative[day - 1]) - 3.5); SpendingChartCanvas.Children.Add(dot);
        }

        // Vertical marker at the latest current-month transaction day, like the reference.
        SpendingChartCanvas.Children.Add(new Line { StartPoint = new Avalonia.Point(X(lastCurrentDay), Math.Max(30, top - 12)), EndPoint = new Avalonia.Point(X(lastCurrentDay), plotBottom), Stroke = Brush("#22C55E"), StrokeThickness = 1, Opacity = .75 });

        var rangeText = new TextBlock { Text = $"{month:MMM d, yyyy} – {month.AddDays(daysInMonth - 1):MMM d, yyyy}", FontSize = 10, Foreground = Brush("#A0A0A0") };
        rangeText.Measure(new Avalonia.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(rangeText, Math.Max(plotLeft, plotLeft + (plotWidth - rangeText.DesiredSize.Width) / 2));
        Canvas.SetTop(rangeText, canvasHeight - 18); SpendingChartCanvas.Children.Add(rangeText);
    }

    private void DrawCategoryScreener()
    {
        CategoryRowsPanel.Children.Clear();
        var selectedDate = DateTime.TryParseExact(_selectedMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var currentRows = _transactions.Where(t => t.Amount < 0 && t.Date >= selectedDate && t.Date < selectedDate.AddMonths(1)).ToList();
        var previousRows = _transactions.Where(t => t.Amount < 0 && t.Date >= selectedDate.AddMonths(-1) && t.Date < selectedDate).ToList();
        var categories = SpendingCategories.Select(name => {
            var items = currentRows.Where(t => CategoryName(t) == name).ToList();
            return new AnalyticsEngine.CategoryTotal(name, -items.Sum(t => t.Amount.GetValueOrDefault()), 0m, items.Count);
        }).ToList();
        var previousByCategory = SpendingCategories.ToDictionary(name => name, name => -previousRows.Where(t => CategoryName(t) == name).Sum(t => t.Amount.GetValueOrDefault()));
        decimal total = categories.Sum(c => c.Spent);

        foreach (var category in categories.Where(c => c.Spent > 0m))
        {
            decimal share = total > 0 ? category.Spent / total : 0;
            decimal previousSpent = previousByCategory.TryGetValue(category.Category, out var previous) ? previous : 0m;
            string changeText = previousSpent > 0
                ? ((category.Spent - previousSpent) / previousSpent).ToString("+0.0%;-0.0%;0.0%", CultureInfo.GetCultureInfo("en-CA"))
                : "—";
            // A rise in expenses is red; a reduction is green, matching the Windows reference.
            string changeColor = previousSpent <= 0 || category.Spent == previousSpent
                ? "#A0A0A0"
                : category.Spent < previousSpent ? "#22C55E" : "#E05260";
            string categoryColor = CategoryColor(category.Category);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,92,54,84,80,140"), Margin = new Thickness(0, 3) };
            var categoryCell = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var badge = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(7),
                Background = Brush("#33" + categoryColor[1..]), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = new TextBlock { Text = category.Category.Length > 0 ? category.Category[..1].ToUpperInvariant() : "?", FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brush(categoryColor), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
            };
            categoryCell.Children.Add(badge);
            var categoryLabels = new StackPanel { Spacing = 1, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            categoryLabels.Children.Add(new TextBlock { Text = category.Category, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brush("#E8E8EA") });
            categoryLabels.Children.Add(new TextBlock { Text = $"{category.Count} transaction{(category.Count == 1 ? "" : "s")}", FontSize = 11, Foreground = Brush("#A0A0A0") });
            Grid.SetColumn(categoryLabels, 1); categoryCell.Children.Add(categoryLabels);
            grid.Children.Add(categoryCell);

            AddCell(grid, category.Spent.ToString("C2", CultureInfo.GetCultureInfo("en-CA")), 1);
            AddCell(grid, category.Count.ToString(CultureInfo.InvariantCulture), 2);
            AddCell(grid, (category.Spent / Math.Max(1, category.Count)).ToString("C2", CultureInfo.GetCultureInfo("en-CA")), 3);
            var changeCell = new TextBlock { Text = changeText, FontSize = 10, Foreground = Brush(changeColor), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            Grid.SetColumn(changeCell, 4); grid.Children.Add(changeCell);

            var sharePanel = new StackPanel { Spacing = 3, Margin = new Thickness(26, 2, 0, 2) };
            sharePanel.Children.Add(new TextBlock { Text = share.ToString("P1", CultureInfo.GetCultureInfo("en-CA")), FontSize = 10, Foreground = Brush("#B8B8BE") });
            var track = new Border { Height = 4, Background = Brush("#303030"), CornerRadius = new CornerRadius(2), Child = new Border { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Width = 110 * (double)share, Background = Brush(categoryColor), CornerRadius = new CornerRadius(2) } };
            sharePanel.Children.Add(track);
            Grid.SetColumn(sharePanel, 5); grid.Children.Add(sharePanel);
            CategoryRowsPanel.Children.Add(grid);
        }
        if (total == 0m) CategoryRowsPanel.Children.Add(InsightText("No expenses recorded for this month.", 12));
    }

    private static void AddCell(Grid grid, string value, int column)
    {
        var cell = new TextBlock { Text = value, FontSize = 10, Foreground = Brush("#B8B8BE"), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        Grid.SetColumn(cell, column); grid.Children.Add(cell);
    }

    private void SaveTransactions()
    {
        Directory.CreateDirectory(_dataDirectory);
        File.WriteAllText(DataFile, JsonSerializer.Serialize(_transactions, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void LoadTransactions()
    {
        if (!File.Exists(DataFile)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<List<Transaction>>(File.ReadAllText(DataFile));
            if (saved is not null) _transactions.AddRange(saved);
        }
        catch { }
    }
}
