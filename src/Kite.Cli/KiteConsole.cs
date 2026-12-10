using Spectre.Console;
using Spectre.Console.Rendering;

namespace Kite.Cli;

/// <summary>
/// Shared <c>Spectre.Console</c> styling, table/panel/tree builders, and console factory
/// supporting full-color interactive terminals as well as clean redirected output in pipes and tests.
/// </summary>
internal static class KiteConsole
{
    public static Color BrandPrimary => Color.DeepSkyBlue1;
    public static Color BrandAccent => Color.Cyan1;
    public static Color BrandSuccess => Color.SpringGreen2;
    public static Color BrandWarn => Color.Gold1;
    public static Color BrandError => Color.Red1;
    public static Color BrandMuted => Color.Grey;

    public static IAnsiConsole Create(TextWriter writer, bool isErrorStream = false)
    {
        if (!isErrorStream && ReferenceEquals(writer, Console.Out) && !Console.IsOutputRedirected)
        {
            return AnsiConsole.Console;
        }

        if (isErrorStream && ReferenceEquals(writer, Console.Error) && !Console.IsErrorRedirected)
        {
            return AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(Console.Error),
                Ansi = AnsiSupport.Detect,
                ColorSystem = ColorSystemSupport.Detect,
                Interactive = InteractionSupport.No
            });
        }

        IAnsiConsole redirected = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No
        });
        redirected.Profile.Width = 240;
        return redirected;
    }

    public static bool CanPromptInteractively(TextWriter output) =>
        ReferenceEquals(output, Console.Out) &&
        !Console.IsInputRedirected &&
        !Console.IsOutputRedirected;

    public static string Esc(string? value) => Markup.Escape(value ?? string.Empty);

    public static void WriteBanner(IAnsiConsole console, string title, string? subtitle = null)
    {
        var rule = new Rule($"[bold deepskyblue1]{Esc(title)}[/]")
        {
            Justification = Justify.Left,
            Style = Style.Parse("cyan dim")
        };
        console.Write(rule);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            console.MarkupLine($"[grey]{Esc(subtitle)}[/]");
        }
    }

    public static Table CreateTable(params string[] columns)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey35);

        foreach (string col in columns)
        {
            table.AddColumn(new TableColumn($"[bold cyan1]{Esc(col)}[/]"));
        }

        return table;
    }

    public static Table CreateKeyValueTable(string keyHeader = "Property", string valueHeader = "Value")
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey35)
            .AddColumn(new TableColumn($"[bold cyan1]{Esc(keyHeader)}[/]").NoWrap())
            .AddColumn(new TableColumn($"[bold cyan1]{Esc(valueHeader)}[/]"));
        return table;
    }

    public static void WritePanel(IAnsiConsole console, string header, string markupBody, Color? borderColor = null)
    {
        var panel = new Panel(new Markup(markupBody))
            .Header($"[bold]{Esc(header)}[/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(borderColor ?? BrandPrimary)
            .Padding(1, 0, 1, 0);
        console.Write(panel);
    }

    public static void WritePanel(IAnsiConsole console, string header, IRenderable content, Color? borderColor = null)
    {
        var panel = new Panel(content)
            .Header($"[bold]{Esc(header)}[/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(borderColor ?? BrandPrimary)
            .Padding(1, 0, 1, 0);
        console.Write(panel);
    }

    public static void WriteSuccess(IAnsiConsole console, string message) =>
        console.MarkupLine($"[bold springgreen2]✓[/] {Esc(message)}");

    public static void WriteWarning(IAnsiConsole console, string message) =>
        console.MarkupLine($"[bold gold1]![/] [yellow]{Esc(message)}[/]");

    public static void WriteError(IAnsiConsole console, string message) =>
        console.MarkupLine($"[bold red1]✗[/] [red]{Esc(message)}[/]");

    public static void WriteInfo(IAnsiConsole console, string message) =>
        console.MarkupLine($"[bold deepskyblue1]•[/] {Esc(message)}");

    public static string StateBadge(bool running, string runningText = "RUNNING", string stoppedText = "STOPPED") =>
        running
            ? $"[bold springgreen2]● {Esc(runningText)}[/]"
            : $"[bold red1]○ {Esc(stoppedText)}[/]";
}
