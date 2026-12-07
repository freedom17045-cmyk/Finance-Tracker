using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Globalization;
using System.Text.Json;

namespace FinanceTracker.Mac;

public partial class MainWindow
{
    private List<Transaction> ValidHistory() => _transactions.Where(t => !t.NeedsReview && t.Date.HasValue && t.Date.Value.Date <= DateTime.Today && t.Amount.HasValue).ToList();
    private static string Cad(decimal n) => n.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));
    private static StackPanel InsightStack() => new() { Spacing = 16, Margin = new Thickness(22, 18, 22, 24) };
    private static Control InsightScroll(StackPanel s) => new ScrollViewer { Content = s, Background = Brush("#101010") };
    private static TextBlock InsightText(string text, double size=12, string color="#A0A0A0", bool bold=false) => new() { Text=text, FontSize=size, Foreground=Brush(color), FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal, TextWrapping=TextWrapping.Wrap, VerticalAlignment=VerticalAlignment.Center };
    private static Border InsightPanel(Control child, int padding=16) => new() { Background=Brush("#191919"), BorderBrush=Brush("#303030"), BorderThickness=new Thickness(1), CornerRadius=new CornerRadius(4), Padding=new Thickness(padding), Child=child };
    private static Control InsightMetric(string label,string value,string color="#FFFFFF") => InsightPanel(new StackPanel { Spacing=8, Children={InsightText(label,12),InsightText(value,28,color,true)} });
    private static Control InsightMetrics(params Control[] items) { var g=new Grid { ColumnDefinitions=new ColumnDefinitions(string.Join(",",items.Select(_=>"*"))), ColumnSpacing=10 }; for(int i=0;i<items.Length;i++){Grid.SetColumn(items[i],i);g.Children.Add(items[i]);} return g; }
    private static Control InsightTableRow(string a,string b,string c,string d,bool header=false,string accent="#EDEDED") {
        var g=new Grid { ColumnDefinitions=new ColumnDefinitions("2*,*,*,1.5*"), ColumnSpacing=12 };
        var values=new[]{a,b,c,d}; for(int i=0;i<4;i++){var t=InsightText(values[i],header?11:13,header?"#A0A0A0":i==1?accent:"#EDEDED",!header&&i==0);Grid.SetColumn(t,i);g.Children.Add(t);}
        return new Border { Padding=new Thickness(12,12), BorderBrush=Brush("#303030"), BorderThickness=new Thickness(0,0,0,1), Child=g };
    }
    private Control BuildForecastPage()
    {
        var s = InsightStack();
        var cutoff = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var history = ValidHistory().Where(t => t.Date!.Value < cutoff && t.Date.Value >= cutoff.AddMonths(-6)).ToList();
        var months = history.GroupBy(t => new DateTime(t.Date!.Value.Year,t.Date.Value.Month,1)).OrderBy(g=>g.Key).Select(g=>new { Month=g.Key, Spent=-g.Where(t=>t.Amount<0).Sum(t=>t.Amount!.Value) }).ToList();
        if (months.Count < 2) { s.Children.Add(CardRow("Insufficient history", "Import at least two completed months of transactions.")); return InsightScroll(s); }
        decimal daily = months.Sum(m=>m.Spent)/months.Sum(m=>DateTime.DaysInMonth(m.Month.Year,m.Month.Month));
        var cards = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing=10 };
        for(int i=0;i<3;i++) { int days=(i+1)*30; var c=InsightMetric($"Next {days} days",Cad(daily*days),"#22C55E"); Grid.SetColumn(c,i); cards.Children.Add(c); }
        s.Children.Add(cards);
        s.Children.Add(Heading("Spending forecast"));
        var canvas = new Canvas { Width=600, Height=210, Background=Brush("#101010") };
        decimal max=Math.Max(1m,Math.Max(months.Max(m=>m.Spent),daily*30));
        double Y(decimal n)=>175-150*(double)(n/max);
        void Line(double x1,double y1,double x2,double y2,string color,bool dashed=false) { var l=new Line { StartPoint=new Point(x1,y1),EndPoint=new Point(x2,y2),Stroke=Brush(color),StrokeThickness= dashed?2:1 }; if(dashed) l.StrokeDashArray=new Avalonia.Collections.AvaloniaList<double>{5,4}; canvas.Children.Add(l); }
        for(int i=0;i<4;i++) Line(10,25+i*50,590,25+i*50,"#303030");
        double step=570.0/(months.Count+2);
        for(int i=1;i<months.Count;i++) Line(15+(i-1)*step,Y(months[i-1].Spent),15+i*step,Y(months[i].Spent),"#22C55E");
        double x=15+(months.Count-1)*step; Line(x,Y(months[^1].Spent),x+step,Y(daily*30),"#22C55E",true); Line(x+step,Y(daily*30),x+3*step,Y(daily*30),"#22C55E",true);
        for(int i=0;i<months.Count+3;i++) { var label=InsightText(i<months.Count?months[i].Month.ToString("MMM"):cutoff.AddMonths(i-months.Count).ToString("MMM"),10); Canvas.SetLeft(label,Math.Min(570,15+i*step)); Canvas.SetTop(label,185); canvas.Children.Add(label); }
        var legend=new StackPanel { Orientation=Orientation.Horizontal, Spacing=20, Children={InsightText("●  Recorded",12,"#22C55E"),InsightText("– –  Forecast",12)} };
        s.Children.Add(InsightPanel(new StackPanel { Spacing=12, Children={legend,new Viewbox { Stretch=Stretch.Uniform, MaxHeight=350, Child=canvas }} }));
        s.Children.Add(InsightText("Historical daily average · Estimates are not guaranteed",11));
        s.Children.Add(Heading("Predicted category expenses · 30 days"));
        var categoryPanel=new StackPanel { Spacing=12 };
        var categories=history.Where(t=>t.Amount<0).GroupBy(t=>t.Category).Select(g=>new { Name=g.Key, Amount=-g.Sum(t=>t.Amount!.Value)*30/months.Sum(m=>DateTime.DaysInMonth(m.Month.Year,m.Month.Month)) }).OrderByDescending(g=>g.Amount).ToList();
        foreach(var g in categories) { var row=new Grid { ColumnDefinitions=new ColumnDefinitions("150,*,100"), ColumnSpacing=12 }; row.Children.Add(InsightText(g.Name,13,"#FFFFFF",true)); var bar=new ProgressBar { Minimum=0,Maximum=100,Value=(double)(g.Amount/Math.Max(1m,daily*30)*100),Height=7,Foreground=Brush("#22C55E"),Background=Brush("#303030"),VerticalAlignment=VerticalAlignment.Center }; Grid.SetColumn(bar,1);row.Children.Add(bar);var amount=InsightText(Cad(g.Amount),13,"#FFFFFF",true);Grid.SetColumn(amount,2);row.Children.Add(amount);categoryPanel.Children.Add(row); }
        s.Children.Add(InsightPanel(categoryPanel));
        AddAiPanel(s,"Explain forecast","Explain the historical spending forecast and uncertainty. Do not invent future transactions.");
        return InsightScroll(s);
    }
    private Control BuildSubscriptionsPage()
    {
        var s=InsightStack(); var candidates=FindRecurringPayments();
        var monthly=candidates.Sum(c=>c.Amount*(c.Frequency=="Weekly"?52m/12:c.Frequency=="Every 2 weeks"?26m/12:c.Frequency=="Every 3 months"?1m/3:1m));
        s.Children.Add(InsightMetrics(InsightMetric("Monthly recurring cost",Cad(monthly)),InsightMetric("Annualized estimate",Cad(monthly*12)),InsightMetric("Detected payments",candidates.Count.ToString(),"#22C55E")));
        s.Children.Add(Heading("Recurring payments")); var table=new StackPanel(); table.Children.Add(InsightTableRow("Merchant","Amount","Frequency","Estimated renewal",true));
        foreach(var c in candidates) { var last=ValidHistory().Where(t=>t.Description==c.Merchant && t.Amount<0).Select(t=>t.Date!.Value).DefaultIfEmpty(DateTime.MinValue).Max(); var next=c.Frequency=="Weekly"?last.AddDays(7):c.Frequency=="Every 2 weeks"?last.AddDays(14):last.AddMonths(c.Frequency=="Every 3 months"?3:1); table.Children.Add(InsightTableRow(c.Merchant,Cad(c.Amount),c.Frequency,next.ToString("MMM d, yyyy"))); }
        if(candidates.Count==0) table.Children.Add(InsightText("No recurring payments detected")); s.Children.Add(InsightPanel(table,8));
        s.Children.Add(InsightText("Verify detected payments; repeated purchases may not be subscriptions.",11)); return InsightScroll(s);
    }
    private Control BuildAlertsPage()
    {
        var s=InsightStack(); var rows=ValidHistory().Where(t=>t.Amount<0).ToList(); int count=0; var table=new StackPanel(); table.Children.Add(InsightTableRow("Merchant","Amount","Date","Alert",true));
        foreach(var g in rows.GroupBy(t=>new { Day=t.Date!.Value.Date,t.Description,t.Amount }).Where(g=>g.Count()>1)) { table.Children.Add(InsightTableRow(g.Key.Description,Cad(-g.Key.Amount!.Value)+" × "+g.Count(),g.Key.Day.ToString("MMM d"),"Possible duplicate",false,"#F87171")); count++; }
        foreach(var g in rows.GroupBy(t=>t.Category)) foreach(var t in g) { var earlier=g.Where(a=>a.Date<t.Date).Select(a=>-a.Amount!.Value).OrderBy(a=>a).ToList(); if(earlier.Count>=5 && -t.Amount!.Value>3*earlier[earlier.Count/2] && -t.Amount.Value>25) { table.Children.Add(InsightTableRow(t.Description,Cad(-t.Amount.Value),t.Date!.Value.ToString("MMM d"),"Large purchase",false,"#FBBF24")); count++; } }
        s.Children.Add(InsightMetrics(InsightMetric("Potential alerts",count.ToString(),count>0?"#FBBF24":"#22C55E"),InsightMetric("Expenses reviewed",rows.Count.ToString()))); s.Children.Add(Heading("Activity review")); if(count==0) table.Children.Add(InsightText("No spending alerts detected")); s.Children.Add(InsightPanel(table,8)); return InsightScroll(s);
    }
    private string AggregateHistory() => JsonSerializer.Serialize(ValidHistory().Where(t=>t.Date!.Value>=DateTime.Today.AddMonths(-12)).GroupBy(t=>t.Date!.Value.ToString("yyyy-MM")).Select(g=>new { month=g.Key,income=g.Where(t=>t.Amount>0).Sum(t=>t.Amount!.Value),expenses=g.Where(t=>t.Amount<0).GroupBy(t=>t.Category).ToDictionary(c=>c.Key,c=>-c.Sum(t=>t.Amount!.Value)) }));
    private void AddAiPanel(StackPanel s,string label,string instruction,bool ask=false)
    {
        var panel=new StackPanel { Spacing=12 }; var question=new TextBox { Watermark="Ask about your recorded spending", MinHeight=70, AcceptsReturn=true, TextWrapping=TextWrapping.Wrap, Background=Brush("#101010") }; if(ask)panel.Children.Add(question);
        var output=new TextBlock { TextWrapping=TextWrapping.Wrap,Foreground=Brush("#EDEDED") };
        var b=ActionButton(label,async (_,_)=> { if(!_chat.IsConnected){output.Text="Connect ChatGPT in Settings first.";return;} if(ValidHistory().Count==0){output.Text="Import transactions first.";return;} if(ask&&string.IsNullOrWhiteSpace(question.Text))return; try { output.Text="Analyzing…"; output.Text=await _chat.SendPromptAsync("Use only the following aggregated CAD financial data. Distinguish estimates from facts. Provide educational budgeting information, not investment advice. "+instruction+"\nQuestion: "+(ask?question.Text:"")+"\nData: "+AggregateHistory()); } catch {output.Text="AI request failed. Check your connection.";} });
        b.Background=Brush("#22C55E"); b.Foreground=Brush("#081A10"); b.FontWeight=FontWeight.SemiBold; panel.Children.Add(b); panel.Children.Add(new TextBlock {Text="AI requests share monthly income and category totals with the connected service.",Foreground=Brush("#A0A0A0"),TextWrapping=TextWrapping.Wrap}); panel.Children.Add(new Border { Background=Brush("#101010"), Padding=new Thickness(14), MinHeight=100, Child=output }); s.Children.Add(InsightPanel(panel));
    }
    private Control BuildAssistantPage(bool ask)
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Background=Brush("#101010") };
        var messages = new StackPanel { Spacing=30, Margin=new Thickness(48,32), MaxWidth=760, HorizontalAlignment=HorizontalAlignment.Stretch };
        var scroll = new ScrollViewer { Content=messages, HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll,1); root.Children.Add(scroll);
        var conversation=new List<string>(); bool busy=false;
        Button Quiet(string label, Action action) {
            var button=ActionButton(label,(_,_)=>action()); button.Background=Brush("Transparent"); button.BorderThickness=new Thickness(0); button.Padding=new Thickness(12,7); button.FontSize=12; button.CornerRadius=new CornerRadius(14); button.Foreground=Brush("#B8B8B8"); return button;
        }
        var header=new Grid { ColumnDefinitions=new ColumnDefinitions("*,Auto"), Margin=new Thickness(28,12,28,12) };
        var top=new Border { Child=header }; root.Children.Add(top);
        var welcome=new StackPanel { Spacing=8, Margin=new Thickness(0,24,0,0) };
        welcome.Children.Add(InsightText("How can I help?",24,"#E5E5E5",true)); welcome.HorizontalAlignment=HorizontalAlignment.Center; welcome.Margin=new Thickness(0,100,0,0);
        messages.Children.Add(welcome);
        var question=new TextBox { Watermark="Message Assistant", AcceptsReturn=true, TextWrapping=TextWrapping.Wrap, MinHeight=56, MaxHeight=160, Background=Brush("Transparent"), Foreground=Brush("#F5F5F5"), BorderThickness=new Thickness(0), Padding=new Thickness(12,10), FontSize=15 };
        var send=new Button { Content="↑", Width=36,Height=36, Padding=new Thickness(0), HorizontalContentAlignment=HorizontalAlignment.Center, VerticalContentAlignment=VerticalAlignment.Center, FontSize=23, Background=Brush("#E8E8E8"),Foreground=Brush("#101010"),CornerRadius=new CornerRadius(18) };
        Avalonia.Controls.ToolTip.SetTip(send,"Send message");
        var actions=new Grid { ColumnDefinitions=new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(send,1);actions.Children.Add(send);
        var composer=new StackPanel { Spacing=8, Children={question,actions} };
        var footer=new StackPanel { Spacing=8, MaxWidth=760, Margin=new Thickness(40,12,40,24), HorizontalAlignment=HorizontalAlignment.Stretch };
        footer.Children.Add(new Border { Background=Brush("#202020"),BorderBrush=Brush("#343434"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(22),Padding=new Thickness(12),Child=composer });
        var privacy=InsightText("ChatGPT receives your messages and monthly financial totals.",11); privacy.TextAlignment=TextAlignment.Center;footer.Children.Add(privacy);Grid.SetRow(footer,2);root.Children.Add(footer);
        void Bottom()=>Avalonia.Threading.Dispatcher.UIThread.Post(()=>scroll.ScrollToEnd());
        void AddMessage(string role,string text) {
            welcome.IsVisible=false;
            var body=new StackPanel { Spacing=7 };
            if(role=="You") { body.Children.Add(InsightText(text,15,"#F5F5F5")); messages.Children.Add(new Border { Background=Brush("#242424"),CornerRadius=new CornerRadius(18),Padding=new Thickness(18,13),MaxWidth=620,HorizontalAlignment=HorizontalAlignment.Right,Child=body }); }
            else {
                body.Children.Add(InsightText("Assistant",12,"#A0A0A0",true));
                foreach(var line in text.Replace("\r", "").Split('\n')) {
                    if(string.IsNullOrWhiteSpace(line)) { body.Children.Add(new Border { Height=5 }); continue; }
                    var clean=line.Trim(); bool heading=clean.StartsWith("#");
                    if(heading)clean=clean.TrimStart('#').Trim();
                    var block=InsightText(clean.Replace("**",""),heading?17:15,"#E8E8E8",heading);block.LineHeight=heading?28:25;body.Children.Add(block);
                }
                var copy=Quiet("Copy response",async ()=>{var clipboard=TopLevel.GetTopLevel(root)?.Clipboard;if(clipboard!=null)await clipboard.SetTextAsync(text);});copy.HorizontalAlignment=HorizontalAlignment.Left;body.Children.Add(copy);messages.Children.Add(new Border { Padding=new Thickness(0,0,0,8), Child=body });
            } Bottom();
        }
        async Task Submit(string text) {
            if(busy||string.IsNullOrWhiteSpace(text))return;
            AddMessage("You",text);question.Text="";
            if(!_chat.IsConnected){AddMessage("Assistant","Connect ChatGPT in Settings first.");return;}
            busy=true;send.IsEnabled=false;var pending=InsightText("Analyzing your finances…",13);messages.Children.Add(pending);Bottom();
            try {
                var reply=await _chat.SendPromptAsync("Provide educational budgeting information, not investment advice. For questions about the user’s finances, use only the aggregated CAD financial data; do not invent transactions or merchant details. If data is empty, explain that when relevant. Distinguish estimates from facts. Use concise paragraphs and short headings; avoid markdown tables. Prior conversation: "+string.Join("\n",conversation.TakeLast(6))+"\nQuestion: "+text+"\nData: "+AggregateHistory());
                conversation.Add("User: "+text);conversation.Add("Assistant: "+reply);messages.Children.Remove(pending);AddMessage("Assistant",reply);
            } catch {messages.Children.Remove(pending);AddMessage("Assistant","AI request failed. Check your connection.");}
            finally {busy=false;send.IsEnabled=true;question.Focus();}
        }
        send.Click+=async (_,_)=>await Submit(question.Text??"");
        question.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, async (_,e)=>{if(e.Key==Avalonia.Input.Key.Enter && e.KeyModifiers==Avalonia.Input.KeyModifiers.None){e.Handled=true;await Submit(question.Text??"");}}, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var fresh=Quiet("New chat",()=>{if(busy)return;conversation.Clear();messages.Children.Clear();messages.Children.Add(welcome);welcome.IsVisible=true;question.Text="";question.Focus();});Grid.SetColumn(fresh,1);header.Children.Add(fresh);
        return root;
    }
    private static Control DetachTool(ScrollViewer viewer)
    {
        var c = (Control)viewer.Content!; viewer.Content=null;
        c.Margin=new Thickness(0);
        return c;
    }
}
