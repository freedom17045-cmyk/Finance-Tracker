using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FinanceTracker.Mac;

/// <summary>
/// Financial calculations ported from the Windows FinanceTracker implementation.
/// All money arithmetic uses decimal. Rows without a valid date or amount are excluded
/// from time-series calculations, but remain in the transaction collection for review.
/// </summary>
public static class AnalyticsEngine
{
    public sealed record Dashboard(decimal Income, decimal Expenses, decimal Net, decimal SavingsRate, int TransactionCount);
    public sealed record MonthlyTotal(DateTime PeriodStart, decimal Income, decimal Expenses, int Count)
    { public decimal Net => Income - Expenses; }
    public sealed record CategoryTotal(string Category, decimal Spent, decimal Income, int Count);
    public sealed record Forecast(decimal? Amount, IReadOnlyList<(DateTime Period, decimal Amount)> Basis, string Message);
    public sealed record Recurring(string Merchant, decimal AverageAmount, string Frequency, int Count, DateTime LatestDate);
    public sealed record GradeResult(string Grade, int Score, int CashFlowPoints, int SavingsPoints, int DebtPoints, string Report);

    private static IEnumerable<Transaction> Valid(IEnumerable<Transaction> rows) => rows.Where(t => t.Date.HasValue && t.Amount.HasValue);
    private static DateTime WeekStart(DateTime date) { int d = ((int)date.DayOfWeek + 6) % 7; return date.Date.AddDays(-d); }

    public static Dashboard GetDashboard(IEnumerable<Transaction> source, string month)
    {
        var rows = source.Where(t => t.Date.HasValue && t.Amount.HasValue && t.Date.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture) == month).ToList();
        decimal income = rows.Where(t => t.Amount > 0).Sum(t => t.Amount!.Value);
        decimal expenses = -rows.Where(t => t.Amount < 0).Sum(t => t.Amount!.Value);
        decimal net = income - expenses;
        return new(income, expenses, net, income > 0 ? net / income : 0m, rows.Count);
    }

    public static IReadOnlyList<MonthlyTotal> MonthlyHistory(IEnumerable<Transaction> source)
    {
        var rows = Valid(source).ToList();
        if (rows.Count == 0) return Array.Empty<MonthlyTotal>();
        var grouped = rows.GroupBy(t => new DateTime(t.Date!.Value.Year, t.Date.Value.Month, 1))
            .ToDictionary(g => g.Key, g => new MonthlyTotal(g.Key,
                g.Where(t => t.Amount > 0).Sum(t => t.Amount!.Value),
                -g.Where(t => t.Amount < 0).Sum(t => t.Amount!.Value), g.Count()));
        var first = grouped.Keys.Min();
        var last = grouped.Keys.Max();
        var result = new List<MonthlyTotal>();
        for (var month = first; month <= last; month = month.AddMonths(1))
            result.Add(grouped.TryGetValue(month, out var total) ? total : new MonthlyTotal(month, 0m, 0m, 0));
        return result;
    }

    public static IReadOnlyList<CategoryTotal> Categories(IEnumerable<Transaction> source, string month)
        => source.Where(t => t.Date.HasValue && t.Amount.HasValue && t.Date.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture) == month)
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Category) ? "Other" : t.Category)
            .Select(g => new CategoryTotal(g.Key, -g.Where(t => t.Amount < 0).Sum(t => t.Amount!.Value), g.Where(t => t.Amount > 0).Sum(t => t.Amount!.Value), g.Count()))
            .OrderByDescending(x => x.Spent).ToList();

    public static Forecast GetForecast(IEnumerable<Transaction> source, string period)
    {
        var expenses = Valid(source).Where(t => t.Amount < 0).ToList();
        var grouped = period switch
        {
            "Weekly" => expenses.GroupBy(t => WeekStart(t.Date!.Value)).OrderBy(g => g.Key).Select(g => (Period:g.Key, Amount:-g.Sum(t => t.Amount!.Value))).ToList(),
            "Yearly" => expenses.GroupBy(t => new DateTime(t.Date!.Value.Year, 1, 1)).OrderBy(g => g.Key).Select(g => (Period:g.Key, Amount:-g.Sum(t => t.Amount!.Value))).ToList(),
            _ => expenses.GroupBy(t => new DateTime(t.Date!.Value.Year, t.Date!.Value.Month, 1)).OrderBy(g => g.Key).Select(g => (Period:g.Key, Amount:-g.Sum(t => t.Amount!.Value))).ToList()
        };
        if (grouped.Count < 2) return new(null, grouped, $"Add expenses from at least two different {period.ToLowerInvariant()} periods to create a prediction.");
        if (grouped.Count >= 2)
        {
            var first = grouped[0].Period;
            var last = grouped[^1].Period;
            var byMonth = grouped.ToDictionary(x => x.Period, x => x.Amount);
            var calendar = new List<(DateTime Period, decimal Amount)>();
            for (var m = first; m <= last; m = period == "Weekly" ? m.AddDays(7) : period == "Yearly" ? m.AddYears(1) : m.AddMonths(1))
                calendar.Add((m, byMonth.TryGetValue(m, out var amount) ? amount : 0m));
            grouped = calendar;
        }
        var recent = grouped.TakeLast(Math.Min(3, grouped.Count)).ToList();
        return new(recent.Average(x => x.Amount), recent, $"Average of the latest {recent.Count} calendar {period.ToLowerInvariant()} periods, including periods with no recorded expenses. This is an estimate, not a guarantee.");
    }

    public static IReadOnlyList<string> FindAnomalies(IEnumerable<Transaction> source, string selectedMonth)
    {
        var rows = Valid(source).ToList();
        var history = rows.Where(t => t.Amount < 0 && t.Date!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture) != selectedMonth).ToList();
        var alerts = new List<string>();
        foreach (var group in rows.Where(t => t.Amount < 0 && t.Date!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture) == selectedMonth).GroupBy(t => t.Category))
        {
            var previous = history.Where(t => t.Category == group.Key).ToList();
            if (previous.Count < 2) continue;
            decimal usual = previous.Average(t => Math.Abs(t.Amount!.Value));
            decimal current = group.Average(t => Math.Abs(t.Amount!.Value));
            if (current > usual * 1.5m && current - usual >= 20m) alerts.Add($"{group.Key}: average transaction is {current:C2}; previous average was {usual:C2}.");
        }
        return alerts;
    }

    public static IReadOnlyList<Recurring> FindRecurring(IEnumerable<Transaction> source, DateTime? today = null)
    {
        var now = (today ?? DateTime.Today).Date;
        var candidates = Valid(source).Where(t => t.Amount < 0 && !string.IsNullOrWhiteSpace(t.Description))
            .GroupBy(t => Regex.Replace(t.Description.Trim().ToLowerInvariant(), @"[^a-z0-9]", ""))
            .Where(g => g.Count() >= 2).Select(g =>
            {
                var rows = g.OrderBy(t => t.Date).ToList();
                var intervals = rows.Zip(rows.Skip(1), (a,b) => (b.Date!.Value-a.Date!.Value).TotalDays).ToList();
                double days = intervals.Average();
                string frequency = days is >= 6 and <= 8 ? "Weekly" : days is >= 12 and <= 16 ? "Every 2 weeks" : days is >= 25 and <= 35 ? "Monthly" : days is >= 80 and <= 100 ? "Every 3 months" : "";
                var amounts = rows.Select(t => Math.Abs(t.Amount!.Value)).ToList();
                decimal average = amounts.Average();
                bool similar = amounts.Max() - amounts.Min() <= Math.Max(3m, average * .15m);
                bool recent = (now - rows[^1].Date!.Value.Date).TotalDays <= Math.Max(45, days * 1.8);
                return new { Rows = rows, Frequency = frequency, Average = average, Similar = similar, Recent = recent, Days = days };
            })
            .Where(x => x.Frequency.Length > 0 && x.Similar && x.Recent)
            .OrderByDescending(x => x.Average).Take(8).ToList();
        return candidates.Select(x => new Recurring(x.Rows[^1].Description, x.Average, x.Frequency, x.Rows.Count, x.Rows[^1].Date!.Value)).ToList();
    }

    public static GradeResult Grade(decimal income, decimal expenses, decimal savings, decimal debtPayments, DateTime? date = null)
    {
        if (income <= 0 || expenses < 0 || savings < 0 || debtPayments < 0) throw new ArgumentOutOfRangeException(nameof(income), "Income must be greater than zero; other values must be non-negative.");
        decimal remaining = income-expenses, cashRate = remaining/income;
        decimal savingsMonths = expenses > 0 ? savings/expenses : savings > 0 ? 12m : 0m;
        decimal debtRate = debtPayments/income;
        int cash = cashRate >= .20m ? 40 : cashRate >= .10m ? 32 : cashRate >= 0 ? 24 : cashRate >= -.10m ? 12 : 0;
        int save = savingsMonths >= 6 ? 35 : savingsMonths >= 3 ? 30 : savingsMonths >= 1 ? 20 : savingsMonths > 0 ? 10 : 0;
        int debt = debtRate <= .10m ? 25 : debtRate <= .20m ? 20 : debtRate <= .35m ? 12 : debtRate <= .50m ? 5 : 0;
        int total = cash+save+debt;
        string grade = total >= 85 ? "A" : total >= 70 ? "B" : total >= 55 ? "C" : total >= 40 ? "D" : "F";
        string summary = grade switch { "A"=>"Strong overall results. Keep monitoring your spending and maintain your savings buffer.", "B"=>"Good overall results. A few improvements could make your finances more resilient.", "C"=>"Mixed results. Review your spending and build more room in your monthly budget.", "D"=>"Your budget may be under pressure. Focus on essential expenses and a manageable savings habit.", _=>"Your current numbers show that your budget needs attention. Consider getting help from a trusted adult or qualified financial professional." };
        var report = new StringBuilder();
        report.AppendLine($"FINANCIAL HEALTH REPORT — {(date ?? DateTime.Now):yyyy-MM-dd}"); report.AppendLine(new string('=',48));
        report.AppendLine($"Overall grade: {grade} ({total}/100 points)"); report.AppendLine(summary); report.AppendLine();
        report.AppendLine("YOUR FINANCIAL INFORMATION"); report.AppendLine($"Monthly income: {income:C2}"); report.AppendLine($"Monthly expenses: {expenses:C2}"); report.AppendLine($"Monthly amount remaining: {remaining:C2}"); report.AppendLine($"Current savings: {savings:C2}"); report.AppendLine($"Monthly debt payments: {debtPayments:C2}"); report.AppendLine();
        report.AppendLine("GRADE BREAKDOWN"); report.AppendLine($"Cash flow: {cash}/40 ({cashRate:P1} of income remains after expenses)"); report.AppendLine($"Savings buffer: {save}/35 ({savingsMonths:0.0} months of expenses covered)"); report.AppendLine($"Debt payments: {debt}/25 ({debtRate:P1} of income goes to debt payments)"); report.AppendLine(); report.AppendLine("SUGGESTED NEXT STEPS");
        report.AppendLine(remaining < 0 ? "• Expenses are higher than income. Review non-essential costs and look for ways to balance the budget." : cashRate < .10m ? "• Try to increase the amount left after monthly expenses, even gradually." : "• Keep tracking your monthly spending and protect the amount left after expenses.");
        report.AppendLine(savingsMonths < 3 ? "• Work toward building an emergency savings buffer over time." : "• Continue maintaining your savings buffer for unexpected costs.");
        report.AppendLine(debtRate > .20m ? "• Debt payments take a sizable share of income. Review repayment costs and avoid taking on unnecessary new debt." : "• Keep debt payments manageable relative to income.");
        report.AppendLine(); report.AppendLine("Scoring guide: cash flow 40 points, savings buffer 35 points, debt payments 25 points."); report.AppendLine("This is a simplified educational estimate based only on the information entered. It is not a credit score, a loan decision, or professional financial advice.");
        return new(grade,total,cash,save,debt,report.ToString());
    }
}
