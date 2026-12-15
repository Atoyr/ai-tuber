using System.Xml.Linq;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>Rendering only. Nothing here (or in MemoryTool schedule) registers an OS job.</summary>
public sealed class MaintenanceScheduleTests
{
    private static MaintenanceSchedule Windows(Func<MaintenanceSchedule, MaintenanceSchedule>? change = null)
    {
        var s = new MaintenanceSchedule
        {
            Platform = "windows", ExecutablePath = @"C:\tools\ai tuber\MemoryTool.exe", WorkingDirectory = @"C:\tools\ai tuber",
            PersonaSlug = "potofu", MemoryPath = @"C:\tools\ai tuber\data\potofu\memory.json",
        };
        return change is null ? s : change(s);
    }

    private static MaintenanceSchedule Systemd(Func<MaintenanceSchedule, MaintenanceSchedule>? change = null)
    {
        var s = new MaintenanceSchedule
        {
            Platform = "systemd", ExecutablePath = "/opt/ai-tuber/MemoryTool", WorkingDirectory = "/opt/ai-tuber",
            PersonaSlug = "potofu", MemoryPath = "/opt/ai-tuber/data/potofu/memory.json", EnvironmentFile = "/etc/ai-tuber/memory.env",
            IntervalHours = 8, StartAt = new TimeOnly(3, 15),
        };
        return change is null ? s : change(s);
    }

    [Fact]
    public void WindowsXmlIsValidAndRunsMissedTriggersWithoutOverlap()
    {
        var xml = XDocument.Parse(Windows().RenderWindowsTaskXml());
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("true", xml.Descendants(ns + "StartWhenAvailable").Single().Value);
        Assert.Equal("IgnoreNew", xml.Descendants(ns + "MultipleInstancesPolicy").Single().Value);
        Assert.Equal("PT6H", xml.Descendants(ns + "Interval").Single().Value);
        Assert.Equal("LeastPrivilege", xml.Descendants(ns + "RunLevel").Single().Value);
        Assert.EndsWith("T04:30:00", xml.Descendants(ns + "StartBoundary").Single().Value);
        Assert.Equal(@"C:\tools\ai tuber\MemoryTool.exe", xml.Descendants(ns + "Command").Single().Value);
        Assert.Equal(@"retention --apply --memory ""C:\tools\ai tuber\data\potofu\memory.json"" --persona potofu",
            xml.Descendants(ns + "Arguments").Single().Value);
    }

    [Fact]
    public void SystemdUnitsArePersistentOneshotWithComputedCalendar()
    {
        var s = Systemd();
        string service = s.RenderSystemdService(), timer = s.RenderSystemdTimer();
        Assert.Contains("Type=oneshot", service);
        Assert.Contains("EnvironmentFile=/etc/ai-tuber/memory.env", service);
        Assert.Contains("ExecStart=/opt/ai-tuber/MemoryTool retention --apply --memory /opt/ai-tuber/data/potofu/memory.json --persona potofu", service);
        Assert.Contains("OnCalendar=*-*-* 03,11,19:15:00", timer);
        Assert.Contains("Persistent=true", timer);
        Assert.Contains("aituber-memory-retention-potofu.timer", string.Join("\n", s.RegistrationCommands("/tmp/out")));
    }

    [Fact]
    public void RegistrationCommandsPreviewFirstAndOnlyDescribeActions()
    {
        var commands = Windows().RegistrationCommands(@"C:\out");
        Assert.StartsWith("& 'C:\\tools\\ai tuber\\MemoryTool.exe' retention --memory", commands[0]); // PowerShell preview, no --apply
        Assert.Contains(commands, c => c.StartsWith("schtasks /Create /TN 'AiTuber memory retention (potofu)' /XML"));
        Assert.DoesNotContain(commands, c => System.Text.RegularExpressions.Regex.IsMatch(c, @" /F(\s|$)")); // never force-overwrite a task
    }

    [Theory]
    [InlineData("platform")]
    [InlineData("slug")]
    [InlineData("slug-newline")]
    [InlineData("interval")]
    [InlineData("relative")]
    [InlineData("quote")]
    [InlineData("percent")]
    [InlineData("memory")]
    public void InvalidSchedulesAreRejected(string damage)
    {
        var s = damage switch
        {
            "platform" => Windows(x => x with { Platform = "cron" }),
            "slug" => Windows(x => x with { PersonaSlug = "Bad Slug" }),
            "slug-newline" => Windows(x => x with { PersonaSlug = "potofu\n" }),
            "interval" => Windows(x => x with { IntervalHours = 5 }),
            "relative" => Windows(x => x with { ExecutablePath = @"tools\MemoryTool.exe" }),
            "quote" => Windows(x => x with { MemoryPath = @"C:\x"" & calc & ""\memory.json" }),
            "percent" => Windows(x => x with { WorkingDirectory = @"C:\%TEMP%" }),
            _ => Windows(x => x with { MemoryPath = @"C:\data\memory.sqlite3" }),
        };
        Assert.Throws<ArgumentException>(() => s.Validate());
    }

    [Fact]
    public void SystemdRejectsWindowsPathsAndSpaces()
    {
        Assert.Throws<ArgumentException>(() => Systemd(x => x with { ExecutablePath = @"C:\tools\MemoryTool.exe" }).Validate());
        Assert.Throws<ArgumentException>(() => Systemd(x => x with { WorkingDirectory = "/opt/ai tuber" }).Validate());
        Assert.Throws<InvalidOperationException>(() => Systemd().RenderWindowsTaskXml());
    }

    [Theory]
    [InlineData("/opt/a\tb")]
    [InlineData("/opt/a\\sb")]
    [InlineData("/opt/a'b")]
    public void SystemdRejectsControlAndEscapeSequences(string path) =>
        Assert.Throws<ArgumentException>(() => Systemd(x => x with { ExecutablePath = path }).Validate());

    [Fact]
    public void CommandsQuoteShellDataAndInstallAsCurrentUser()
    {
        var windows = Windows(x => x with { ExecutablePath = @"C:\tools\it's $(unsafe)\MemoryTool.exe" });
        Assert.StartsWith("& 'C:\\tools\\it''s $(unsafe)\\MemoryTool.exe'", windows.RegistrationCommands(@"C:\out")[0]);
        var commands = Systemd().RegistrationCommands("/tmp/out;echo 'unsafe'");
        Assert.Contains(commands, c => c.Contains("'/tmp/out;echo '\"'\"'unsafe'\"'\"'/"));
        Assert.Contains(commands, c => c.StartsWith("systemctl --user enable"));
        Assert.DoesNotContain(commands, c => c.Contains("sudo") || c.Contains("/etc/systemd/system"));
    }
}
