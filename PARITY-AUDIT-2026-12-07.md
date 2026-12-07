# FinanceTracker Mac parity audit — 2026-12-07

This audit compares the supplied `FinanceTracker_Windows_Read_Every_Row` project with the supplied `FinanceTracker_Mac_Exact_Screenshot_Layout` project.

## Changes made in this Mac update

- Added responsive width rules for the navigation rail, transaction watchlist, and right-side entry panel. The layout retains the Windows-reference proportions at the 1600-DIP design width and reduces side-panel widths on smaller windows so the center chart keeps more space.
- Set the initial window height to 920 DIPs and minimum size to 1320 × 720 DIPs, matching the Windows reference project's base window dimensions more closely.
- Connected the top-left transaction search field. It now filters by merchant/description, category, displayed amount, and date; the count shows visible versus total rows while searching.
- Connected the product-photo picker and preview.
- Connected product-photo identification to the existing ChatGPT image + web-search workflow. It fills the merchant/product field and amount only when a positive CAD price is returned, and shows the source retailer and notes for the user to verify.
- Implemented Category Screener month-over-month change percentages. Expense increases are red; reductions are green; unavailable comparisons show an em dash. Added category colour markers and transaction-count sublabels to match the reference design.

## Windows features found in the supplied reference

The Windows source includes dedicated workflows for: dashboard and transaction watchlist; transaction filtering and selection/removal; CSV import/export; TD screenshot and TD CSV import; TD CSV folder watching; product-photo selection and AI identification; merchant logo resolution; quick add and purchase lookup; monthly dashboard metrics; daily trend chart; category screener; anomaly alerts; recurring-payment detection; weekly/monthly/yearly trends and forecasts; category analytics; budgets; monthly reports; savings goals; financial-health grading; ChatGPT connection management; and settings/help.

## Mac status after this update

| Area | Status |
|---|---|
| Main dashboard layout and chart | Present; responsive side-panel sizing improved; exact pixel parity still needs a screenshot from the running Mac app |
| Transaction watchlist and merchant logos | Present |
| Search transactions | Implemented in this update |
| Transaction history page | Present, with selection/removal actions |
| CSV import/export | Present; Mac CSV parser supports headered files and the five-column TD export pattern |
| TD screenshot import | Present through ChatGPT image analysis; requires connected ChatGPT and real-image verification |
| TD automatic folder watcher | Not yet ported to macOS |
| Product photo selection and identification | Implemented in this update; requires connected ChatGPT and a real product-image test |
| Month-over-month category change | Implemented in this update |
| Trends, forecasts, recurring payments | Present in simplified form; not yet feature-identical to Windows |
| Anomaly alerts | Windows has a dedicated anomaly workflow; Mac still needs a complete equivalent screen and controls |
| Budgets and savings goals | Present in simplified form |
| Reports | Present as monthly summaries; Windows DataGrid/report detail and grade-report workflow are not fully ported |
| Financial-health grading | Not yet ported as a complete Mac workflow |
| TD account-balance tracking and automatic import status | Not yet fully ported |
| Appearance scaling | Responsive panel widths added; Avalonia/macOS display scaling is still governed by system DPI. Per-control typography and spacing have not been proven pixel-identical at every screen resolution |

## Verification performed

- XAML parsed as XML.
- All XAML event handler names referenced by this update were checked against the code-behind.
- ZIP archive integrity checked after packaging.
- Static source checks performed for the responsive layout, product-image workflow, search filter, and category change calculation.

## Verification not performed

The build environment used for this packaging pass does not have the .NET 10 SDK or a macOS/Avalonia runtime. Therefore `dotnet build`, app launch, live ChatGPT sign-in, live web price lookup, Retina/DPI scaling, and screenshot pixel-difference comparison were not run. Do not treat this ZIP as a verified complete Windows-feature parity release yet.

## Build on Mac

```bash
cd ~/Documents/FinanceTracker/FinanceTracker.Mac
dotnet restore
dotnet build
dotnet run
```

Back up the existing project and transaction data before replacing files.
