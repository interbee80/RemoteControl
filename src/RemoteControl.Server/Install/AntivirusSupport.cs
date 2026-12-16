using RemoteControl.Server.Legacy;
using System.Diagnostics;
using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // типы старого обмена помечены устаревшими намеренно: он ещё работает

namespace RemoteControl.Server.Install;

/// <summary>Обнаруженный антивирусный продукт.</summary>
public sealed class DetectedAntivirus
{
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Сырое значение productState из Windows Security Center (битовая маска).</summary>
    public long ProductState { get; set; }

    public string? ProductExe { get; set; }

    /// <summary>Как продукт был обнаружен (Security Center, служба, процесс).</summary>
    public string? Source { get; set; }

    /// <summary>Продукт включён (бит 0x1000 состояния).</summary>
    public bool Enabled => (ProductState & 0x1000) != 0;

    /// <summary>Базы устарели (бит 0x0010).</summary>
    public bool Outdated => (ProductState & 0x0010) != 0;

    public bool IsDefender => DisplayName.Contains("Defender", StringComparison.OrdinalIgnoreCase);

    public string StateText =>
        (ProductState == 0
            ? "состояние не сообщается"
            : (Enabled ? "включён" : "выключен") + (Outdated ? ", базы устарели" : string.Empty)) +
        (Source is null ? string.Empty : $" [{Source}]");

    public override string ToString() => $"{DisplayName} — {StateText}";
}

/// <summary>
/// Помощь с исключениями антивирусов при установке.
///
/// Важно понимать границы возможного:
///   • универсального API для добавления исключений в произвольный антивирус не существует;
///   • программно и поддерживаемо это можно сделать только для Microsoft Defender
///     (командлеты Add-MpPreference / Remove-MpPreference);
///   • остальные продукты (Kaspersky, ESET, Dr.Web, Bitdefender, Avast, Sophos…) настраиваются
///     в их собственном интерфейсе или через централизованную политику (KSC, ESET PROTECT, Intune);
///     прямое изменение их конфигурации блокируется самозащитой и выглядит как атака.
///
/// Поэтому здесь: обнаружение установленных продуктов, автоматические исключения для Defender,
/// подробная инструкция под каждый найденный продукт и проверка результата.
/// </summary>
public static class AntivirusSupport
{
    /// <summary>Каталоги и процессы, которые нужно исключать из проверок.</summary>
    public static IReadOnlyList<string> DefaultExclusionPaths =>
    [
        Installer.InstallRoot,
        Core.Util.RcPaths.ServerRoot,
    ];

    public static IReadOnlyList<string> DefaultExclusionProcesses =>
    [
        "RemoteControl.Server.exe",
        "RemoteControl.Client.exe",
    ];

    // ------------------------------------------------------------------ обнаружение

    private const string DetectCommand =
        "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;" +
        "$ErrorActionPreference='SilentlyContinue';" +
        "$done=$false;$r=@();$err='';" +
        "foreach($ns in 'root/SecurityCenter2','root/SecurityCenter'){" +
        "try{$p=Get-CimInstance -Namespace $ns -ClassName AntiVirusProduct -ErrorAction Stop;$done=$true;" +
        "if($p){$r+=$p|Select-Object @{n='name';e={$_.displayName}},@{n='state';e={$_.productState}},@{n='exe';e={$_.pathToSignedProductExe}}};break}" +
        "catch{$err=$_.Exception.Message}};" +
        "if(-not $done){'ERROR:'+$err}else{if($r.Count -gt 0){$r|ConvertTo-Json -Compress}else{'EMPTY'}}";

    /// <summary>Список зарегистрированных в Windows антивирусов (Windows Security Center).</summary>
    public static List<DetectedAntivirus> Detect(out string? error)
    {
        error = null;
        var result = new List<DetectedAntivirus>();

        if (!TryRunPowerShell(DetectCommand, out var output, out var stderr, out var exitCode))
        {
            error = "Не удалось запустить PowerShell для опроса антивирусов: " + stderr.Trim();
            result.AddRange(DetectFromRegistry());
            return result;
        }

        var json = output.Trim();
        if (json.StartsWith("ERROR:", StringComparison.Ordinal))
        {
            error = json[6..].Trim();
            if (error.Length == 0)
            {
                error = "Windows Security Center недоступен";
            }
        }
        else if (exitCode != 0 && json.Length == 0)
        {
            error = string.IsNullOrWhiteSpace(stderr) ? $"код {exitCode}" : stderr.Trim();
        }
        else if (json.Length > 0 && json != "EMPTY")
        {
            try
            {
                if (json.StartsWith('{'))
                {
                    json = "[" + json + "]";
                }

                var items = RcJson.Deserialize<List<AntivirusEntry>>(Encoding.UTF8.GetBytes(json));
                foreach (var item in items ?? [])
                {
                    if (string.IsNullOrWhiteSpace(item.Name))
                    {
                        continue;
                    }

                    result.Add(new DetectedAntivirus
                    {
                        DisplayName = item.Name.Trim(),
                        ProductState = item.State ?? 0,
                        ProductExe = string.IsNullOrWhiteSpace(item.Exe) ? null : item.Exe,
                        Source = "Windows Security Center",
                    });
                }
            }
            catch (Exception ex)
            {
                error = "Не удалось разобрать ответ Windows Security Center: " + ex.Message;
            }
        }

        // Дополняем данными из реестра служб: часть продуктов не регистрируется
        // в Security Center, а в ограниченных сеансах WMI вообще недоступен.
        foreach (var heuristic in DetectFromRegistry())
        {
            if (result.Any(existing => NamesLookSame(existing.DisplayName, heuristic.DisplayName)))
            {
                continue;
            }

            result.Add(heuristic);
        }

        return result;
    }

    private static bool NamesLookSame(string left, string right)
    {
        static string Key(string value)
        {
            var letters = value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
            return new string(letters);
        }

        var a = Key(left);
        var b = Key(right);
        if (a.Length < 4 || b.Length < 4)
        {
            return a == b;
        }

        return a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);
    }

    /// <summary>
    /// Резервное обнаружение: службы из реестра и работающие процессы.
    /// Работает без WMI и находит продукты, которые не отчитываются в Security Center.
    /// Результаты группируются по продукту: Kaspersky ставит десяток служб-драйверов,
    /// и в отчёте должен быть один продукт, а не пятнадцать строк.
    /// </summary>
    public static List<DetectedAntivirus> DetectFromRegistry()
    {
        var digests = new Dictionary<string, ProductDigest>(StringComparer.OrdinalIgnoreCase);

        void Register(string product, string evidence)
        {
            if (!digests.TryGetValue(product, out var digest))
            {
                digest = new ProductDigest { Name = product };
                digests[product] = digest;
            }

            digest.Evidence.Add(evidence);
        }

        try
        {
            using var services = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services");
            if (services is not null)
            {
                foreach (var serviceName in services.GetSubKeyNames())
                {
                    using var key = services.OpenSubKey(serviceName);
                    var display = key?.GetValue("DisplayName") as string ?? string.Empty;
                    var product = ClassifyService(serviceName, display);
                    if (product is null)
                    {
                        continue;
                    }

                    Register(product, serviceName);
                    if (!string.IsNullOrWhiteSpace(display) && !display.StartsWith('@'))
                    {
                        digests[product].ConsiderDetail(display);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Обнаружение антивирусов по службам: {ex.Message}", nameof(AntivirusSupport));
        }

        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var product = ClassifyProcess(process.ProcessName);
                    if (product is not null)
                    {
                        Register(product, process.ProcessName + ".exe");
                    }
                }
                catch
                {
                    // к некоторым процессам нет доступа — это нормально
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Обнаружение антивирусов по процессам: {ex.Message}", nameof(AntivirusSupport));
        }

        return digests.Values
            .Select(digest => new DetectedAntivirus
            {
                DisplayName = digest.Detail is null ? digest.Name : $"{digest.Name} ({digest.Detail})",
                ProductState = 0,
                Source = digest.DescribeEvidence(),
            })
            .ToList();
    }

    /// <summary>Продукт, собранный из нескольких признаков (служб и процессов).</summary>
    private sealed class ProductDigest
    {
        public required string Name { get; init; }

        /// <summary>Наиболее информальное отображаемое имя службы (например, с версией).</summary>
        public string? Detail { get; private set; }

        public List<string> Evidence { get; } = [];

        public void ConsiderDetail(string display)
        {
            // Предпочитаем имя с версией и без служебных уточнений.
            if (Detail is null ||
                (display.Contains("Service", StringComparison.OrdinalIgnoreCase) &&
                 !Detail.Contains("Service", StringComparison.OrdinalIgnoreCase)))
            {
                Detail = display;
            }
        }

        public string DescribeEvidence()
        {
            var unique = Evidence.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var processes = unique.Where(item => item.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
            var services = unique.Except(processes, StringComparer.OrdinalIgnoreCase).ToList();

            var parts = new List<string>();
            if (services.Count > 0)
            {
                var shown = string.Join(", ", services.Take(4));
                var rest = services.Count > 4 ? $" и ещё {services.Count - 4}" : string.Empty;
                parts.Add($"службы: {shown}{rest}");
            }

            if (processes.Count > 0)
            {
                parts.Add($"процессы: {string.Join(", ", processes)}");
            }

            return string.Join("; ", parts);
        }
    }

    /// <summary>
    /// Определить продукт по службе. Сопоставление строгое: точное имя службы,
    /// семейство имён вендора или слово продукта в отображаемом имени — иначе
    /// легко получить ложные срабатывания вида «DsmSvc → ESET».
    /// </summary>
    private static string? ClassifyService(string serviceName, string displayName)
    {
        foreach (var known in KnownServiceNames)
        {
            if (string.Equals(serviceName, known.Name, StringComparison.OrdinalIgnoreCase))
            {
                return known.ProductName;
            }
        }

        foreach (var family in ServiceNameFamilies)
        {
            if (serviceName.StartsWith(family.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                return family.ProductName;
            }
        }

        if (!string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith('@'))
        {
            foreach (var word in DisplayNameWords)
            {
                if (ContainsWord(displayName, word.Pattern))
                {
                    return word.ProductName;
                }
            }
        }

        return null;
    }

    private static string? ClassifyProcess(string processName)
    {
        foreach (var process in ProcessSignals)
        {
            if (string.Equals(processName, process.Pattern, StringComparison.OrdinalIgnoreCase))
            {
                return process.ProductName;
            }
        }

        return null;
    }

    /// <summary>Поиск слова с границами: «eset» не должно находиться внутри других слов.</summary>
    private static bool ContainsWord(string haystack, string word)
    {
        var index = 0;
        while (index < haystack.Length)
        {
            index = haystack.IndexOf(word, index, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            var before = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            var afterIndex = index + word.Length;
            var after = afterIndex >= haystack.Length || (!char.IsLetterOrDigit(haystack[afterIndex]) &&
                                                          haystack[afterIndex] != '-');
            if (before && after)
            {
                return true;
            }

            index = afterIndex;
        }

        return false;
    }

    private readonly record struct ServiceMatch(string Name, string ProductName);

    private readonly record struct NameFamily(string Prefix, string ProductName);

    private readonly record struct ProductWord(string Pattern, string ProductName);

    /// <summary>Точные имена служб — самый надёжный признак.</summary>
    private static readonly ServiceMatch[] KnownServiceNames =
    [
        new("WinDefend", "Microsoft Defender Antivirus"),
        new("ekrn", "ESET"),
        new("VSSERV", "Bitdefender"),
        new("bdservicehost", "Bitdefender"),
        new("SAVService", "Sophos"),
        new("SophosHealth", "Sophos"),
        new("TmListen", "Trend Micro"),
        new("MBAMService", "Malwarebytes"),
        new("SentinelAgent", "SentinelOne"),
        new("CSFalconService", "CrowdStrike Falcon"),
        new("SepMasterService", "Symantec Endpoint Protection"),
        new("klnagent", "Kaspersky Security Center Agent"),
        new("avast! Antivirus", "Avast"),
        new("AvastSvc", "Avast"),
        new("AVG Antivirus", "AVG"),
        new("DrWebCom", "Dr.Web"),
    ];

    /// <summary>Семейства имён служб вендора (драйверы и вспомогательные службы).</summary>
    private static readonly NameFamily[] ServiceNameFamilies =
    [
        new("AVP", "Kaspersky"),
        new("klflt", "Kaspersky"),
        new("klif", "Kaspersky"),
        new("klhk", "Kaspersky"),
        new("klkbdflt", "Kaspersky"),
        new("klmouflt", "Kaspersky"),
        new("klpnpflt", "Kaspersky"),
        new("klgse", "Kaspersky"),
        new("klbackup", "Kaspersky"),
        new("klvssbridge", "Kaspersky"),
        new("cm_km", "Kaspersky"),
        new("kpm_service", "Kaspersky Password Manager"),
        new("eamonm", "ESET"),
        new("ehdrv", "ESET"),
        new("epfw", "ESET"),
        new("eoppmon", "ESET"),
        new("eelam", "ESET"),
        new("gzflt", "Bitdefender"),
        new("asw", "Avast"),
        new("avg", "AVG"),
        new("dwprot", "Dr.Web"),
    ];

    /// <summary>Слова продукта в отображаемом имени службы (с границами слова).</summary>
    private static readonly ProductWord[] DisplayNameWords =
    [
        new("Kaspersky", "Kaspersky"),
        new("ESET", "ESET"),
        new("Bitdefender", "Bitdefender"),
        new("Dr.Web", "Dr.Web"),
        new("Sophos", "Sophos"),
        new("Trend Micro", "Trend Micro"),
        new("McAfee", "McAfee / Trellix"),
        new("Trellix", "McAfee / Trellix"),
        new("Malwarebytes", "Malwarebytes"),
        new("SentinelOne", "SentinelOne"),
        new("CrowdStrike", "CrowdStrike Falcon"),
        new("Symantec", "Symantec Endpoint Protection"),
        new("Avast", "Avast"),
        new("AVG", "AVG"),
        new("Defender", "Microsoft Defender Antivirus"),
    ];

    private static readonly ProductWord[] ProcessSignals =
    [
        new("avp", "Kaspersky"),
        new("avpui", "Kaspersky"),
        new("kavfs", "Kaspersky"),
        new("kpm", "Kaspersky Password Manager"),
        new("ekrn", "ESET"),
        new("egui", "ESET"),
        new("vsserv", "Bitdefender"),
        new("bdagent", "Bitdefender"),
        new("avastui", "Avast"),
        new("aswidsagent", "Avast"),
        new("avgui", "AVG"),
        new("spiderg3", "Dr.Web"),
        new("drwebscd", "Dr.Web"),
        new("sophos", "Sophos"),
        new("tmccsf", "Trend Micro"),
        new("msmpeng", "Microsoft Defender Antivirus"),
        new("mbam", "Malwarebytes"),
        new("sentinelagent", "SentinelOne"),
        new("csfalconservice", "CrowdStrike Falcon"),
    ];

    private sealed class AntivirusEntry
    {
        public string? Name { get; set; }
        public long? State { get; set; }
        public string? Exe { get; set; }
    }

    /// <summary>Доступен ли командлет управления Microsoft Defender.</summary>
    public static bool IsDefenderManagementAvailable()
    {
        if (!TryRunPowerShell("if(Get-Command Add-MpPreference -ErrorAction SilentlyContinue){'yes'}else{'no'}",
                out var output, out _, out _))
        {
            return false;
        }

        return output.Contains("yes", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ исключения Defender

    /// <summary>Текущие исключения Defender (пути и процессы).</summary>
    public static (List<string> Paths, List<string> Processes) GetDefenderExclusions()
    {
        var paths = new List<string>();
        var processes = new List<string>();

        const string command =
            "$ErrorActionPreference='SilentlyContinue';$p=Get-MpPreference;" +
            "'PATHS:' + (($p.ExclusionPath) -join '|');'PROC:' + (($p.ExclusionProcess) -join '|')";

        if (!TryRunPowerShell(command, out var output, out _, out _))
        {
            return (paths, processes);
        }

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("PATHS:", StringComparison.Ordinal))
            {
                paths.AddRange(SplitList(trimmed[6..]));
            }
            else if (trimmed.StartsWith("PROC:", StringComparison.Ordinal))
            {
                processes.AddRange(SplitList(trimmed[5..]));
            }
        }

        return (paths, processes);
    }

    private static IEnumerable<string> SplitList(string value)
        => value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Добавить исключения Microsoft Defender (поддерживаемый способ).</summary>
    public static (bool Success, string Message) AddDefenderExclusions(IEnumerable<string> paths,
        IEnumerable<string> processes)
    {
        var pathList = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var processList = processes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var command = new StringBuilder();
        command.Append("$ErrorActionPreference='Stop';");
        command.Append("Add-MpPreference");
        if (pathList.Count > 0)
        {
            command.Append(" -ExclusionPath ").Append(Quote(pathList));
        }

        if (processList.Count > 0)
        {
            command.Append(" -ExclusionProcess ").Append(Quote(processList));
        }

        command.Append(";'OK'");

        if (!TryRunPowerShell(command.ToString(), out var output, out var stderr, out var exitCode))
        {
            return (false, "Не удалось выполнить Add-MpPreference: " + stderr.Trim());
        }

        if (exitCode != 0 || !output.Contains("OK", StringComparison.Ordinal))
        {
            var reason = string.IsNullOrWhiteSpace(stderr) ? $"код {exitCode}" : stderr.Trim();
            return (false, "Defender не принял исключения: " + reason +
                           " (возможно, включена защита от изменений — Tamper Protection)");
        }

        // Проверяем, что исключения действительно применились.
        var (currentPaths, currentProcesses) = GetDefenderExclusions();
        var missingPaths = pathList
            .Where(path => !currentPaths.Any(p => string.Equals(p.TrimEnd('\\'), path.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var missingProcesses = processList
            .Where(process => !currentProcesses.Any(p => string.Equals(p, process, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (missingPaths.Count > 0 || missingProcesses.Count > 0)
        {
            return (false, "Исключения добавлены не полностью: " +
                           string.Join(", ", missingPaths.Concat(missingProcesses)));
        }

        return (true, $"Добавлены исключения Microsoft Defender: папок {pathList.Count}, процессов {processList.Count}");
    }

    /// <summary>Удалить добавленные нами исключения Defender (при удалении службы).</summary>
    public static (bool Success, string Message) RemoveDefenderExclusions(IEnumerable<string> paths,
        IEnumerable<string> processes)
    {
        var pathList = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var processList = processes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var command = new StringBuilder();
        command.Append("$ErrorActionPreference='SilentlyContinue';");
        command.Append("Remove-MpPreference");
        if (pathList.Count > 0)
        {
            command.Append(" -ExclusionPath ").Append(Quote(pathList));
        }

        if (processList.Count > 0)
        {
            command.Append(" -ExclusionProcess ").Append(Quote(processList));
        }

        command.Append(";'OK'");

        if (!TryRunPowerShell(command.ToString(), out var output, out var stderr, out var exitCode))
        {
            return (false, "Не удалось выполнить Remove-MpPreference: " + stderr.Trim());
        }

        if (exitCode != 0)
        {
            return (false, "Defender не снял исключения: " +
                           (string.IsNullOrWhiteSpace(stderr) ? $"код {exitCode}" : stderr.Trim()));
        }

        var (currentPaths, currentProcesses) = GetDefenderExclusions();
        var leftPaths = currentPaths.Count(p => pathList.Any(x =>
            string.Equals(p.TrimEnd('\\'), x.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));
        var leftProcesses = currentProcesses.Count(p => processList.Any(x =>
            string.Equals(p, x, StringComparison.OrdinalIgnoreCase)));

        return leftPaths + leftProcesses == 0
            ? (true, "Исключения Microsoft Defender для RemoteControl сняты.")
            : (false, $"Часть исключений осталась: папок {leftPaths}, процессов {leftProcesses}. Удалите вручную.");
    }

    private static string Quote(IEnumerable<string> values)
        => string.Join(",", values.Select(v => "'" + v.Replace("'", "''") + "'"));

    // ------------------------------------------------------------------ инструкции

    /// <summary>Текстовая инструкция по исключениям для найденных продуктов.</summary>
    public static string BuildGuide(IReadOnlyList<DetectedAntivirus> detected, string installRoot,
        string dataRoot)
    {
        var builder = new StringBuilder();
        builder.AppendLine("RemoteControl: что добавить в исключения антивируса");
        builder.AppendLine(new string('=', 72));
        builder.AppendLine();
        builder.AppendLine("Программа удалённого управления по своим возможностям совпадает с RAT");
        builder.AppendLine("(захват экрана, внедрение ввода, служба от SYSTEM, отключение устройств ввода),");
        builder.AppendLine("поэтому антивирус обязан реагировать. Лечится это исключениями и подписью,");
        builder.AppendLine("а не отключением защиты.");
        builder.AppendLine();
        builder.AppendLine("Добавьте в исключения следующие объекты:");
        builder.AppendLine($"  Папки:    {installRoot}");
        builder.AppendLine($"            {dataRoot}");
        builder.AppendLine("  Процессы: RemoteControl.Server.exe");
        builder.AppendLine("            RemoteControl.Client.exe");
        builder.AppendLine();
        builder.AppendLine("ВАЖНО: у большинства продуктов недостаточно добавить только файлы.");
        builder.AppendLine("Обязательно добавьте исполняемый файл в «доверенные приложения» с отключением");
        builder.AppendLine("контроля активности, иначе поведенческий модуль продолжит блокировать службу.");
        builder.AppendLine();

        if (detected.Count == 0)
        {
            builder.AppendLine("Антивирусы через Windows Security Center не обнаружены — ");
            builder.AppendLine("проверьте вручную, что установлено на компьютере.");
            builder.AppendLine();
        }
        else
        {
            builder.AppendLine($"Обнаружено продуктов: {detected.Count}");
            foreach (var product in detected)
            {
                builder.AppendLine($"  • {product}");
            }

            builder.AppendLine();
        }

        var printed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var product in detected)
        {
            if (GetVendorSection(product.DisplayName) is { } section && printed.Add(section.Key))
            {
                builder.AppendLine(section.Text);
            }
        }

        if (detected.Count > 0 && printed.Count == 0)
        {
            builder.AppendLine(GenericSection);
        }
        else if (detected.Count == 0)
        {
            builder.AppendLine(GenericSection);
        }

        builder.AppendLine(DefenderSection);
        builder.AppendLine();
        builder.AppendLine("После добавления исключений запустите службу:");
        builder.AppendLine("  sc.exe start RemoteControlServer");
        builder.AppendLine("или");
        builder.AppendLine($"  \"{Path.Combine(installRoot, "RemoteControl.Server.exe")}\" --start");
        builder.AppendLine();
        builder.AppendLine("Проверить, что служба работает и пишет журнал:");
        builder.AppendLine($"  \"{Path.Combine(installRoot, "RemoteControl.Server.exe")}\" --status");
        builder.AppendLine($"  Get-Content '{Path.Combine(dataRoot, "logs", "remotecontrol.log")}' -Tail 40");
        builder.AppendLine();
        builder.AppendLine("Снятие исключений при удалении программы обязательно — иначе вы оставите");
        builder.AppendLine("в системе доверенную папку с исполняемыми файлами.");
        return builder.ToString();
    }

    private const string DefenderSection = """
        ── Microsoft Defender ─────────────────────────────────────────────────────
        Автоматически: RemoteControl.Server.exe --exclusions  (командлеты Add-MpPreference).
        Вручную:      Безопасность Windows → Защита от вирусов и угроз →
                      Параметры → Исключения → Добавить или удалить исключения.
        Групповые политики: Computer Configuration → Administrative Templates →
                      Windows Components → Microsoft Defender Antivirus → Exclusions →
                      Path Exclusions (и Process Exclusions).
        Intune:       Defender CSP, ExcludedPaths / ExcludedProcesses.
        Также проверьте правила ASR (Attack Surface Reduction) и «Контролируемый доступ
        к папкам» — они настраиваются отдельно от исключений и могут блокировать запись
        в %ProgramData%\RemoteControl.
        """;

    private const string GenericSection = """
        ── Общий порядок для любого антивируса ───────────────────────────────────
        1. Исключения файлов/папок: добавьте обе папки из списка выше.
           Если продукт умеет — отметьте «включая вложенные папки» и все компоненты защиты.
        2. Доверенные приложения (Trusted applications / Allow list): добавьте
           RemoteControl.Server.exe и включите для него:
             • не сканировать открываемые файлы;
             • не контролировать активность приложения;
             • не контролировать доступ к реестру;
             • не контролировать доступ к сети;
             • не блокировать сетевой трафик.
        3. Проверьте отдельно: сетевой экран/контроль подключений (нужен входящий
           TCP и UDP), защита от шифрования/вымогателей (запись в ProgramData),
           контроль изменений системы (создание службы).
        4. Если продукт управляется централизованно (KSC, ESET PROTECT, Sophos Central,
           Intune), правьте политику на сервере управления, а не локально.
        """;

    private static readonly Dictionary<string, (string Key, string Text)> Vendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Kaspersky"] = ("kaspersky", """
            ── Kaspersky (KAV/KIS/KTS/Plus/Premium, Kaspersky Endpoint Security) ──────
            Настройки → Угрозы и исключения:
              1) Исключения → Добавить → укажите папки из списка выше, отметьте все
                 компоненты защиты, срок действия — «бессрочно».
              2) Доверенные приложения → Добавить → выбрать
                 C:\Program Files\RemoteControl\RemoteControl.Server.exe и включить:
                   • Не сканировать открываемые файлы
                   • Не контролировать активность приложения   ← критично, без этого
                     поведенческий модуль продолжит убивать процесс при создании службы
                   • Не контролировать доступ к реестру
                   • Не контролировать доступ к сети
                   • Не блокировать сетевой трафик
            Kaspersky Endpoint Security в составе Kaspersky Security Center: те же два
            раздела настраиваются политикой (Настройки → Дополнительно → Угрозы и исключения,
            и Доверенные приложения). Для парка машин это единственный правильный путь.
            Самозащиту отключать не нужно и не следует.
            Признак блокировки: процесс установки завершается без сообщения, а в журнале
            событий Windows появляются записи провайдера avp.
            """),

        ["ESET"] = ("eset", """
            ── ESET (NOD32, Internet Security, Endpoint) ────────────────────────────
            Дополнительные параметры (F5) → Защита от обнаружения → Исключения →
            Добавить: папки из списка. Для исключения поведения используйте
            «Обнаружение угроз → Исключения по поведению» либо HIPS-правило
            (Дополнительные параметры → HIPS → Правила → Разрешить для приложения).
            Централизованно — политика в ESET PROTECT.
            """),

        ["Dr.Web"] = ("drweb", """
            ── Dr.Web ───────────────────────────────────────────────────────────────
            Настройки → Исключения → Добавить (файлы и папки из списка).
            Для поведения: Настройки → Превентивная защита → Доверенные процессы →
            добавить RemoteControl.Server.exe. Централизованно — политика в Dr.Web
            Enterprise Security Suite (Администратор → Политики → Исключения).
            """),

        ["Bitdefender"] = ("bitdefender", """
            ── Bitdefender ──────────────────────────────────────────────────────────
            Защита → Антивирус → Настройки → Управление исключениями → Добавить папку.
            Для поведения: Защита → Дополнительно → «Приложения, к которым не применяются
            правила поведения» (Bitdefender GravityZone: политика → Исключения и
            исключения процессов).
            """),

        ["Avast"] = ("avast", """
            ── Avast / AVG ──────────────────────────────────────────────────────────
            Меню → Настройки → Общие → Исключения → Добавить исключение (папка/файл).
            Для поведения: Настройки → Защита → Основные модули защиты → «Разрешить
            список приложений»/«Исключения поведения» — добавьте RemoteControl.Server.exe.
            """),

        ["Sophos"] = ("sophos", """
            ── Sophos ───────────────────────────────────────────────────────────────
            Sophos Central → Политики → Исключения → «Добавить исключение» (путь и SHA-256
            файла). Обязательно добавьте исключение поведенческого анализа
            (Sophos Intercept X → Исключения → «Обнаружение по поведению»).
            """),

        ["Trend"] = ("trend", """
            ── Trend Micro ──────────────────────────────────────────────────────────
            Консоль → Исключения (файлы/папки) + отдельно «Исключения поведения»
            (Behavior Monitoring Exceptions) для RemoteControl.Server.exe.
            """),
    };

    private static (string Key, string Text)? GetVendorSection(string displayName)
    {
        foreach (var vendor in Vendors)
        {
            if (displayName.Contains(vendor.Key, StringComparison.OrdinalIgnoreCase))
            {
                return (vendor.Value.Key, vendor.Value.Text);
            }
        }

        return null;
    }

    /// <summary>Записать инструкцию в файл (в корне данных и рядом с программой).</summary>
    public static string WriteGuideFile(string dataRoot, string content, out string? error)
    {
        error = null;
        try
        {
            Core.Util.RcPaths.EnsureDirectory(dataRoot);
            var path = Path.Combine(dataRoot, "ANTIVIRUS-EXCLUSIONS.txt");
            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return path;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return string.Empty;
        }
    }

    // ------------------------------------------------------------------ запуск PowerShell

    private static bool TryRunPowerShell(string command, out string stdout, out string stderr, out int exitCode)
    {
        stdout = string.Empty;
        stderr = string.Empty;
        exitCode = -1;

        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // Аргументы собираем одной строкой: внутри команды используются только
        // одинарные кавычки, поэтому внешние двойные не конфликтуют.
        startInfo.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + command + "\"";

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                stderr = "не удалось запустить powershell.exe";
                return false;
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(60_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignore
                }

                stderr = "таймаут выполнения PowerShell (60 с)";
                return false;
            }

            stdout = outputTask.GetAwaiter().GetResult();
            stderr = errorTask.GetAwaiter().GetResult();
            exitCode = process.ExitCode;
            return true;
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            Log.Debug($"Запуск PowerShell: {ex.Message}", nameof(AntivirusSupport));
            return false;
        }
    }

    /// <summary>Краткая сводка для консоли установщика и команды --status.</summary>
    public static void PrintSummary(Action<string> write, bool verbose)
    {
        var detected = Detect(out var error);
        if (error is not null)
        {
            write($"  Windows Security Center: {error} (использовано резервное обнаружение)");
        }

        if (detected.Count > 0)
        {
            write($"  Обнаружены средства защиты ({detected.Count}):");
            foreach (var product in detected)
            {
                write($"    • {product}");
            }
        }
        else if (error is null)
        {
            write("  Средства защиты не обнаружены.");
        }

        if (!IsDefenderManagementAvailable())
        {
            return;
        }

        var (paths, processes) = GetDefenderExclusions();
        var ours = paths.Where(p => DefaultExclusionPaths.Any(d =>
            string.Equals(p.TrimEnd('\\'), d.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))).ToList();
        var ourProcesses = processes.Where(p => DefaultExclusionProcesses.Any(d =>
            string.Equals(p, d, StringComparison.OrdinalIgnoreCase))).ToList();

        write(ours.Count > 0 || ourProcesses.Count > 0
            ? $"  Microsoft Defender: исключения RemoteControl добавлены (папок {ours.Count}, процессов {ourProcesses.Count})."
            : "  Microsoft Defender: исключений для RemoteControl нет.");

        if (verbose)
        {
            foreach (var path in paths)
            {
                write($"    исключение: {path}");
            }
        }
    }
}
