// PowerShell: 객체 안에 비밀(스크립트 본문 · IIS 연결 비밀번호)이 든 원본은 속성 이름을 명시한 조회만 자동 승인
using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // '*' 를 적지 않아도 모든 속성을 내는 도구가 있다: ConvertTo-Csv · Html · Xml, 정해진 보기가 없는 객체의 Format-List, Get-Member(NoteProperty 값).
    // Get-Command 의 결과에는 스크립트 · 함수 본문(ScriptContents · Definition)이, IIS 사이트에는 "다음 계정으로 연결" 비밀번호가 들어 있다.
    // 막을 속성을 나열하면 Module → Definition, Collection → virtualDirectory → password 처럼 돌아가는 길이 남으므로, 아래 원본은 아는 속성 이름만 받는다.

    /// <summary>Get-Command · Get-Module 뒤에서 읽어도 되는 속성 (모듈 ↔ 명령으로 서로 건너가므로 한 목록)</summary>
    private static readonly HashSet<string> PsCommandProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "CommandType", "Version", "Source", "ModuleName", "Path", "Extension", "Visibility", "DisplayName", "HelpUri", "HelpFile", "Verb", "Noun", "DLL",
        "ImplementingType", "DefaultParameterSet", "ParameterSets", "Parameters", "OutputType", "Options", "RemotingCapability", "PSSnapIn", "FileVersionInfo",
        "ResolvedCommand", "ReferencedCommand", "Module",
        "ModuleType", "ModuleBase", "RootModule", "Guid", "Author", "CompanyName", "Copyright", "Description", "Prefix", "Tags", "ProjectUri", "LicenseUri",
        "PowerShellVersion", "ClrVersion", "DotNetFrameworkVersion", "CompatiblePSEditions", "HelpInfoUri", "NestedModules", "RequiredModules",
        "ExportedCommands", "ExportedFunctions", "ExportedCmdlets", "ExportedAliases",   // ExportedVariables 는 뺀다: .Values 가 모듈 변수의 값을 낸다
        "Count", "Length", "Group", "Keys", "Values",
    };

    /// <summary>Get-Website · Get-IISSite 뒤에서 읽어도 되는 속성. Collection 은 bindings 바로 뒤에서만 (사이트의 Collection 은 응용 프로그램 → 가상 폴더의 비밀번호로 이어진다)</summary>
    private static readonly HashSet<string> PsIisProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "Id", "State", "PhysicalPath", "ApplicationPool", "ServerAutoStart", "EnabledProtocols", "Limits", "LogFile",
        "Bindings", "Protocol", "BindingInformation", "SslFlags", "CertificateHash", "CertificateStoreName", "Host", "EndPoint",
        "Count", "Length", "Group", "Values",
    };

    private static readonly Dictionary<string, HashSet<string>> PsNamedPropSources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Get-Command"] = PsCommandProps, ["Get-Module"] = PsCommandProps,
        ["Get-Website"] = PsIisProps, ["Get-IISSite"] = PsIisProps,
    };

    /// <summary>
    /// 값이 다시 객체인 속성: 표 · 목록 · Csv 에서는 이름만 나오지만 ConvertTo-Json · ConvertTo-Xml 은 안쪽까지 직렬화한다
    /// (실측: Get-Command 함수 | Select-Object Module | ConvertTo-Json 에 모듈 본문이 나온다)
    /// </summary>
    private static readonly HashSet<string> PsNestedProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Module", "ResolvedCommand", "ReferencedCommand", "Parameters", "ParameterSets", "NestedModules", "RequiredModules",
        "ExportedCommands", "ExportedFunctions", "ExportedCmdlets", "ExportedAliases", "ExportedVariables", "Group", "Values", "Bindings", "Limits", "LogFile",
    };

    private static readonly string[] PsFormatListParams = { "property", "groupby", "view", "showerror", "displayerror", "force", "expand", "inputobject" };

    /// <summary>
    /// 첫 구간이 PsNamedPropSources 일 때 | 뒤 k 번째 구간 검사. names 는 PsSinkPropsOk 가 뽑은 속성 이름 자리의 낱말, chains 는 블록 안의 $_ 뒤 속성 연쇄(a.b)
    /// </summary>
    private static bool PsNamedPropsOk(List<List<PsTok>> pipeline, List<string?> cmdlets, int k, List<PsTok> args, out string reason)
    {
        reason = "";
        var src = cmdlets[0];
        if (src == null || !PsNamedPropSources.TryGetValue(src, out var allowed)) return true;
        var cmdlet = cmdlets[k]!;
        if (cmdlet.StartsWith("ConvertTo-", StringComparison.Ordinal))
        {
            // 앞에서 속성을 골라 새 객체로 만든 경우만. 이름은 그 Select-Object 구간에서 이미 보았다
            if (!PsProjectedBefore(pipeline, cmdlets, k)) { reason = $"{src} 의 결과를 {cmdlet} 로 통째로 펼침 — 앞에 Select-Object 로 속성 이름을 명시해야 함"; return false; }
            if (cmdlet is "ConvertTo-Json" or "ConvertTo-Xml" && pipeline.Take(k).Skip(1).Any(s => PsPropNameTokens(s).Any(PsNestedProps.Contains)))
            { reason = $"{cmdlet} 은 안쪽 객체까지 펼친다 (Module · Group · Bindings …)"; return false; }
            return true;
        }
        if (cmdlet == "Get-Member" && allowed == PsIisProps) { reason = $"{src} | Get-Member 는 속성 값까지 보여 준다"; return false; }
        if (cmdlet == "Format-List" && !PsFormatNamed(args) && !PsProjectedBefore(pipeline, cmdlets, k) && !PsModuleView(src, cmdlets, k))
        { reason = $"{src} | Format-List 는 속성 이름을 명시해야 함 (이름이 없으면 모든 속성이 나온다)"; return false; }
        if (cmdlet == "Select-Object" && !PsSelectExplicit(args) && args.Any(a => a.Kind == PsKind.Word && PsParamName(a.Text, out var p) && p.Length >= 3 && "excludeproperty".StartsWith(p, StringComparison.Ordinal)))
        { reason = "-ExcludeProperty 만 쓴 Select-Object (PowerShell 7 은 나머지 속성을 모두 고른다)"; return false; }

        IEnumerable<string> names;
        if (args.Any(a => a.Kind == PsKind.Block))
            names = args.Where(a => a.Kind == PsKind.Block).SelectMany(b => b.Inner).Where(t => t.Kind == PsKind.Word && PsBlockPropRx.IsMatch(t.Text))
                .Select(t => t.Text.IndexOf('.') is var dot and >= 0 ? t.Text[(dot + 1)..] : "").Where(n => n.Length > 0);
        else if (cmdlet == "Where-Object") names = PsWhereSimpleNames(args);
        else if (PsPropSinks.Contains(cmdlet)) names = PsPropNameTokens(PsWithoutActionParams(args)).Where(n => !n.All(char.IsAsciiDigit));   // -First 5 의 값
        else return true;
        foreach (var n in names)
        {
            var parts = n.Split('.');
            for (var i = 0; i < parts.Length; i++)
            {
                if (allowed.Contains(parts[i])) continue;
                if (allowed == PsIisProps && i > 0 && parts[i].Equals("Collection", StringComparison.OrdinalIgnoreCase) && parts[i - 1].Equals("Bindings", StringComparison.OrdinalIgnoreCase)) continue;
                reason = $"{src} 뒤에서 허용 목록에 없는 속성: {n}";
                return false;
            }
        }
        return true;
    }

    /// <summary>Get-Module 결과 그대로의 Format-List 는 정해진 보기(이름 · 경로 · 설명 · 내보낸 명령)만 낸다 (실측). 사이에서 다른 객체로 바뀔 수 있으면 아니다</summary>
    private static bool PsModuleView(string src, List<string?> cmdlets, int k) =>
        src.Equals("Get-Module", StringComparison.OrdinalIgnoreCase) && cmdlets.Take(k).Skip(1).All(c => c is "Where-Object" or "Sort-Object");

    /// <summary>Format-List 가 속성 이름을 명시했는가 (-Property 값 또는 위치 인자). -GroupBy · -View · -Expand 의 값은 속성 목록이 아니다. 모르는 매개변수가 있으면 false</summary>
    private static bool PsFormatNamed(List<PsTok> args)
    {
        var named = false;
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind == PsKind.Comma) continue;
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p)) { named = true; continue; }
            var m = PsFormatListParams.Where(n => n.StartsWith(p, StringComparison.Ordinal)).ToList();
            if (m.Count != 1 || m[0] == "inputobject") return false;
            if (m[0] is "force" or "showerror" or "displayerror") continue;
            var colon = args[k].Text.IndexOf(':');
            var attached = colon >= 0 && colon < args[k].Text.Length - 1;
            if (m[0] == "property") { named |= attached; continue; }   // 떨어진 값은 다음 낱말에서 센다
            if (!attached) k++;
            while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;   // 쉼표로 이어진 값도 속성 목록이 아니다
        }
        return named;
    }

    /// <summary>블록 없는 Where-Object 에서 속성 이름이 될 수 있는 낱말</summary>
    private static List<string> PsWhereSimpleNames(List<PsTok> args)
    {
        var names = new List<string>();
        // 단순 형태: 속성 이름은 -Property 값, 없으면 첫 위치 인자 (첫 낱말이 연산자면 어디든 올 수 있어 전부 본다)
        var words = args.Where(a => a.Kind is PsKind.Word or PsKind.Str).ToList();
        var hasProp = false;
        for (var k = 0; k < words.Count; k++)
        {
            if (words[k].Kind != PsKind.Word || !PsParamName(words[k].Text, out var p) || !"property".StartsWith(p, StringComparison.Ordinal)) continue;
            hasProp = true;
            var colon = words[k].Text.IndexOf(':');
            if (colon >= 0 && colon < words[k].Text.Length - 1) names.Add(words[k].Text[(colon + 1)..]);
            else if (k + 1 < words.Count) names.Add(words[k + 1].Text);
        }
        if (!hasProp && words.Count > 0)
        {
            if (words[0].Kind == PsKind.Word && words[0].Text.StartsWith('-')) names.AddRange(words.Select(w => w.Text));
            else names.Add(words[0].Text);
        }
        return names;
    }

    // ---------------------------------------------------------------- 그 밖의 원본: 공통 속성 허용 목록

    /// <summary>
    /// 전용 목록(PsNamedPropSources)이 없는 모든 원본 뒤에서 읽어도 되는 속성. 막을 이름을 나열하면 모든 객체에 있는 메타 속성
    /// ($_.PSObject.Properties.Value · $_.CimInstanceProperties.Value)으로 StartInfo 의 환경 변수 · 예약 작업의 명령줄이 이름 없이 나온다 (5.1 실측).
    /// 넣지 않는 것: 메타 속성(PSObject · PSBase · CimClass …), 무엇이든 담는 컬렉션과 그 값(Properties · Members · Value · Values · Group · Item · Entries),
    /// 명령줄(CommandLine · PathName · BinaryPathName · Command · Actions · Arguments), 환경 변수(StartInfo · Environment)
    /// </summary>
    private static readonly HashSet<string> PsCommonProps = new(StringComparer.OrdinalIgnoreCase)
    {
        // 공통 · 집계 (Measure-Object · Group-Object · Select-String 결과)
        "Name", "Id", "Status", "State", "DisplayName", "Description", "Caption", "Version", "Type", "Path", "Enabled", "Length", "Size", "Count",
        "Sum", "Average", "Maximum", "Minimum", "Line", "LineNumber", "FileName",
        // 프로세스
        "ProcessName", "ProcessId", "PID", "ParentProcessId", "CPU", "WS", "WorkingSet", "WorkingSet64", "WorkingSetSize", "PM", "NPM", "VM", "PrivateMemorySize", "PrivateMemorySize64",
        "PagedMemorySize", "PagedMemorySize64", "NonpagedSystemMemorySize64", "VirtualMemorySize", "VirtualMemorySize64", "PeakWorkingSet64", "PageFileUsage",
        "Handles", "HandleCount", "ThreadCount", "StartTime", "TotalProcessorTime", "UserProcessorTime", "PrivilegedProcessorTime", "KernelModeTime", "UserModeTime",
        "Responding", "HasExited", "PriorityClass", "BasePriority", "Priority", "SessionId", "SI", "Company", "Product", "ProductVersion", "FileVersion", "FileDescription", "ExecutablePath", "CreationDate",
        // 서비스 · 예약 작업
        "ServiceName", "ServiceType", "StartType", "StartMode", "StartName", "Started", "ExitCode", "DelayedAutoStart", "CanStop", "CanShutdown", "CanPauseAndContinue",
        "DependentServices", "RequiredServices", "ServicesDependedOn",
        "TaskName", "TaskPath", "Author", "Date", "LastRunTime", "LastTaskResult", "NextRunTime", "NumberOfMissedRuns",
        // 파일 · ACL · 서명 · 해시 · 인증서
        "FullName", "BaseName", "Extension", "DirectoryName", "Mode", "Attributes", "IsReadOnly", "PSIsContainer", "Exists", "LinkType", "VersionInfo", "OriginalFilename", "ProductName", "CompanyName",
        "LastWriteTime", "LastWriteTimeUtc", "LastAccessTime", "LastAccessTimeUtc", "CreationTime", "CreationTimeUtc",
        "Owner", "Access", "AccessToString", "IdentityReference", "FileSystemRights", "AccessControlType", "IsInherited", "InheritanceFlags", "PropagationFlags", "AreAccessRulesProtected",
        "Algorithm", "Hash", "SignerCertificate", "StatusMessage", "SignatureType", "IsOSBinary",
        "Subject", "Issuer", "Thumbprint", "NotBefore", "NotAfter", "SerialNumber", "FriendlyName", "HasPrivateKey", "DnsNameList", "EnhancedKeyUsageList",
        // 날짜 · 기간
        "DateTime", "Year", "Month", "Day", "Hour", "Minute", "Second", "DayOfWeek", "DayOfYear", "Days", "Hours", "Minutes", "Seconds", "TotalDays", "TotalHours", "TotalMinutes", "TotalSeconds", "Ticks",
        // 시스템 · 하드웨어
        "BuildNumber", "ServicePackMajorVersion", "OSArchitecture", "InstallDate", "LastBootUpTime", "LocalDateTime", "FreePhysicalMemory", "TotalVisibleMemorySize", "FreeVirtualMemory", "TotalVirtualMemorySize",
        "CSName", "Domain", "PartOfDomain", "Workgroup", "DomainRole", "Manufacturer", "Model", "SystemType", "TotalPhysicalMemory", "NumberOfProcessors", "NumberOfLogicalProcessors", "NumberOfCores",
        "NumberOfEnabledCore", "LoadPercentage", "MaxClockSpeed", "CurrentClockSpeed", "SocketDesignation", "L2CacheSize", "L3CacheSize", "SMBIOSBIOSVersion", "ReleaseDate", "Capacity", "Speed", "PartNumber",
        "BankLabel", "DeviceLocator", "DriverVersion", "AdapterRAM", "AllocatedBaseSize", "CurrentUsage", "PeakUsage", "Bias", "StandardName", "BaseUtcOffset", "SupportsDaylightSavingTime",
        "OsName", "OsVersion", "OsBuildNumber", "OsHardwareAbstractionLayer", "OsUptime", "OsLastBootUpTime", "OsInstallDate", "OsLocalDateTime", "OsTotalVisibleMemorySize", "OsFreePhysicalMemory",
        "WindowsVersion", "WindowsProductName", "WindowsEditionId", "WindowsInstallationType", "WindowsBuildLabEx", "TimeZone", "CsDomain", "CsManufacturer", "CsModel", "CsProcessors",
        "CsNumberOfProcessors", "CsNumberOfLogicalProcessors", "CsTotalPhysicalMemory", "CsPartOfDomain", "BiosVersion", "BiosReleaseDate", "BiosSMBIOSBIOSVersion", "HyperVisorPresent",
        "HotFixID", "InstalledOn", "InstalledBy", "Installed", "InstallState", "FeatureType", "Depth", "Parent",
        // 성능 카운터
        "CounterSamples", "CookedValue", "RawValue", "InstanceName", "Timestamp", "CounterSetName", "CounterSetType", "PercentProcessorTime", "PercentPrivilegedTime", "PercentCommittedBytesInUse", "PercentIdleTime", "PercentDiskTime", "AvailableMBytes", "AvailableBytes",
        "CommittedBytes", "PagesPersec", "DiskReadsPersec", "DiskWritesPersec", "DiskReadBytesPersec", "DiskWriteBytesPersec", "CurrentDiskQueueLength", "AvgDiskQueueLength",
        "BytesReceivedPersec", "BytesSentPersec", "BytesTotalPersec", "IDProcess", "WorkingSetPrivate", "PrivateBytes",
        // 디스크
        "DeviceID", "DriveLetter", "DriveType", "FileSystem", "FileSystemType", "FileSystemLabel", "VolumeName", "VolumeSerialNumber", "UniqueId", "Label", "FreeSpace", "SizeRemaining", "AllocationUnitSize", "BlockSize", "Used", "Free", "Provider", "Root",
        "HealthStatus", "OperationalStatus", "Number", "DiskNumber", "PartitionNumber", "PartitionStyle", "NumberOfPartitions", "Partitions", "AllocatedSize", "LargestFreeExtent", "Offset", "GptType",
        "IsBoot", "IsSystem", "IsActive", "IsOffline", "IsHidden", "BusType", "MediaType", "InterfaceType", "SpindleSpeed", "Usage", "CanPool", "FirmwareVersion",
        // 네트워크
        "LocalAddress", "LocalPort", "RemoteAddress", "RemotePort", "OwningProcess", "AppliedSetting", "InterfaceAlias", "InterfaceIndex", "ifIndex", "ifAlias", "InterfaceDescription", "InterfaceMetric",
        "IPAddress", "IPv4Address", "IPv6Address", "IPv4DefaultGateway", "IPv6DefaultGateway", "DNSServer", "NetProfile", "AddressFamily", "AddressState", "PrefixLength", "PrefixOrigin", "SuffixOrigin", "SkipAsSource",
        "DestinationPrefix", "NextHop", "RouteMetric", "Protocol", "ServerAddresses", "ConnectionState", "Dhcp", "NlMtu", "LinkLayerAddress",
        "MacAddress", "LinkSpeed", "MediaConnectionState", "AdminStatus", "ifOperStatus", "DriverDate", "DriverInformation", "FullDuplex", "VlanID", "NetConnectionID", "NetConnectionStatus", "NetEnabled",
        "ReceivedBytes", "SentBytes", "ReceivedUnicastPackets", "SentUnicastPackets", "ReceivedDiscardedPackets", "OutboundDiscardedPackets", "ReceivedPacketErrors", "OutboundPacketErrors",
        "IPSubnet", "DefaultIPGateway", "DNSServerSearchOrder", "DNSDomain", "DHCPEnabled", "DHCPServer", "IPEnabled",
        "Direction", "Action", "Profile", "DisplayGroup", "PolicyStoreSource", "EdgeTraversalPolicy", "PrimaryStatus", "DefaultInboundAction", "DefaultOutboundAction", "LogAllowed", "LogBlocked", "LogMaxSizeKilobytes",
        "Entry", "RecordName", "RecordType", "TimeToLive", "TTL", "Section", "NameHost", "NameExchange", "Data", "DataLength", "IP4Address", "IP6Address",
        "ScopeName", "ShareState", "ShareType", "CurrentUsers", "EncryptData", "FolderEnumerationMode", "ClientComputerName", "ClientUserName", "NumOpens", "Dialect",
        "BindingInformation", "SslFlags",
        // 이벤트 로그
        "TimeCreated", "Level", "LevelDisplayName", "ProviderName", "ProviderId", "LogName", "MachineName", "Message", "RecordId", "TaskDisplayName", "OpcodeDisplayName", "KeywordsDisplayNames", "UserId", "ThreadId",
        "Index", "EntryType", "InstanceId", "EventID", "TimeGenerated", "TimeWritten", "Source", "UserName", "Category", "CategoryNumber", "Log", "LogDisplayName", "MaximumKilobytes", "OverflowAction", "MinimumRetentionDays",
        "RecordCount", "IsEnabled", "FileSize", "LogMode", "MaximumSizeInBytes", "LogFilePath", "IsLogFull",
        // 계정 · 보안 상태
        "SID", "ObjectClass", "PrincipalSource", "LastLogon", "PasswordLastSet", "PasswordExpires", "PasswordRequired", "PasswordChangeableDate", "UserMayChangePassword", "AccountExpires",
        "AMServiceEnabled", "AMRunningMode", "AMProductVersion", "AMEngineVersion", "AntivirusEnabled", "AntispywareEnabled", "RealTimeProtectionEnabled", "BehaviorMonitorEnabled", "IoavProtectionEnabled",
        "OnAccessProtectionEnabled", "NISEnabled", "IsTamperProtected", "AntivirusSignatureVersion", "AntivirusSignatureLastUpdated", "AntivirusSignatureAge", "AntispywareSignatureLastUpdated",
        "QuickScanAge", "QuickScanEndTime", "FullScanAge", "FullScanEndTime", "ComputerState",
    };

    /// <summary>속성 이름(연쇄 a.b 는 마디마다)이 모두 공통 허용 목록에 있는가. 전용 목록이 있는 원본은 PsNamedPropsOk 가 본다</summary>
    private static bool PsCommonPropsOk(IEnumerable<string> names, string? src, out string reason)
    {
        reason = "";
        if (src != null && PsNamedPropSources.ContainsKey(src)) return true;
        foreach (var n in names)
        {
            if (n.Split('.').All(PsCommonProps.Contains)) continue;
            reason = $"허용 목록에 없는 속성: {n}";
            return false;
        }
        return true;
    }

    /// <summary>
    /// | 뒤 도구의 매개변수 중 값이 속성 이름이 아닌 것 (정확한 이름만 — 약어로 쓰면 값이 속성 이름으로 검사돼 승인 창으로 간다).
    /// 같은 이름도 cmdlet 마다 뜻이 다르므로 cmdlet 별로 적는다: -Expand 는 Format-* 에서는 열거형이지만 Select-Object 에서는 -ExpandProperty 의 약어다
    /// </summary>
    private static bool PsNonPropParam(string cmdlet, string p) => cmdlet switch
    {
        "Format-Table" or "Format-List" or "Format-Wide" => p is "view" or "expand",
        "Sort-Object" or "Group-Object" => p == "culture",
        "ConvertTo-Csv" => p == "delimiter",
        "ConvertTo-Xml" => p == "as",
        "ConvertTo-Html" => p is "as" or "title" or "head" or "body" or "precontent" or "postcontent",
        _ => false,
    };

    /// <summary>-ErrorAction · -WarningAction · -InformationAction 과 그 값을 뺀 인자. 값이 정해진 낱말 하나일 때만 빼고, 아니면 남겨 속성 이름으로 검사한다</summary>
    private static List<PsTok> PsWithoutActionParams(List<PsTok> args)
    {
        var kept = new List<PsTok>();
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind == PsKind.Word && PsParamName(args[k].Text, out var p) && p is "erroraction" or "warningaction" or "informationaction" or "ea" or "infa")
            {
                var colon = args[k].Text.IndexOf(':');
                var attached = colon >= 0 && colon < args[k].Text.Length - 1;
                var last = attached ? k : k + 1;
                var value = attached ? args[k].Text[(colon + 1)..] : last < args.Count && args[last].Kind is PsKind.Word or PsKind.Str ? args[last].Text : "";
                if (value.ToLowerInvariant() is "silentlycontinue" or "continue" or "ignore" or "stop" && !(last + 1 < args.Count && args[last + 1].Kind == PsKind.Comma))
                { k = last; continue; }
            }
            kept.Add(args[k]);
        }
        return kept;
    }

    /// <summary>
    /// 허용 목록과 비교할 속성 이름들. 숫자(-First 5)와 낱개 * (PsPropNamesOk 가 원본별로 본다), 속성 이름이 아닌 값은 뺀다.
    /// 뺄 속성(-ExcludeProperty)의 이름은 아무것도 펼치지 않지만, 그것만 쓰면 PowerShell 7 은 나머지를 모두 고르므로 * 를 막는 원본에서는 빼지 않는다
    /// </summary>
    private static List<string> PsPropNameValues(string cmdlet, string? src, List<PsTok> args)
    {
        var kept = new List<PsTok>();
        args = PsWithoutActionParams(args);
        for (var k = 0; k < args.Count; k++)
        {
            var skip = args[k].Kind == PsKind.Word && PsParamName(args[k].Text, out var p) &&
                       (PsNonPropParam(cmdlet, p) || p == "excludeproperty" && cmdlet == "Select-Object" && !(src != null && PsStarUnsafeSources.Contains(src)));
            if (!skip) { kept.Add(args[k]); continue; }
            var colon = args[k].Text.IndexOf(':');
            if (colon < 0 || colon == args[k].Text.Length - 1) k++;
            while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;
        }
        return PsPropNameTokens(kept).Where(n => n != "*" && !n.All(char.IsAsciiDigit)).ToList();
    }

    /// <summary>Select-Object -ExpandProperty * (약어 포함) — 이름을 적지 않고 속성을 펼친다</summary>
    private static bool PsExpandsStar(List<PsTok> args)
    {
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p) || !"expandproperty".StartsWith(p, StringComparison.Ordinal)) continue;
            if (args[k].Text.Contains('*') || k + 1 < args.Count && args[k + 1].Text.Contains('*')) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- 이름을 적지 않아도 값이 나오는 원본

    /// <summary>명령줄(CommandLine · PathName · Command)이 든 WMI 클래스</summary>
    private static readonly HashSet<string> PsWmiCommandLineClasses = new(StringComparer.OrdinalIgnoreCase) { "Win32_Process", "Win32_Service", "Win32_StartupCommand" };

    /// <summary>
    /// 명령줄이 든 WMI 클래스를 통째로 펼치지 않는가. 이름을 고른 뒤(Select-Object · Format-* 이름, ForEach-Object, Measure-Object)는 허용 목록이 이미 보았다.
    /// 첫 구간의 -Property · WQL 열로 고른 이름은 | 없이도 그대로 표시되므로(5.1 실측) 여기서 같은 허용 목록으로 본다.
    /// 실측(5.1): '*' · ConvertTo-Csv 는 CommandLine 을 내고, Get-WmiObject Win32_Process 와 Win32_StartupCommand 는 기본 표시만으로도 낸다
    /// </summary>
    private static bool PsWmiCommandLineOk(List<List<PsTok>> pipeline, List<string?> cmdlets, out string reason)
    {
        reason = "";
        if (cmdlets[0] is not ("Get-CimInstance" or "Get-WmiObject")) return true;
        static List<PsTok> Args(List<PsTok> stage) => stage.Where(t => t.Kind != PsKind.Redir).Skip(1).ToList();
        if (!PsWmiOk(cmdlets[0]!, Args(pipeline[0]), out var cls, out var columns, out reason)) return false;
        if (!PsWmiCommandLineClasses.Contains(cls!)) return true;
        if (columns.FirstOrDefault(c => !PsCommonProps.Contains(c)) is { } column)
        { reason = $"{cls} 에서 허용 목록에 없는 속성을 고름: {column}"; return false; }
        for (var k = 1; k < pipeline.Count; k++)
        {
            var c = cmdlets[k];
            if (c == null) continue;
            var args = Args(pipeline[k]);
            var star = PsPropNameTokens(args).Contains("*");
            if (c is "ForEach-Object" or "Measure-Object" || c == "Select-Object" && PsSelectExplicit(args)) return true;
            if (c is "Format-Table" or "Format-List" or "Format-Wide" && !star && PsFormatNamed(args)) return true;
            if (star && PsPropSinks.Contains(c) || c.StartsWith("ConvertTo-", StringComparison.Ordinal) ||
                c == "Select-Object" && args.Any(a => a.Kind == PsKind.Word && PsParamName(a.Text, out var p) && p.StartsWith("exc", StringComparison.Ordinal)))
            { reason = $"{cls} 의 모든 속성에는 명령줄이 들어 있음 — 속성 이름을 명시해야 함"; return false; }
        }
        if (cls!.Equals("Win32_StartupCommand", StringComparison.OrdinalIgnoreCase) || cls.Equals("Win32_Process", StringComparison.OrdinalIgnoreCase) && cmdlets[0] == "Get-WmiObject")
        { reason = $"{cmdlets[0]} {cls} 는 기본 표시에 명령줄이 나옴 — 속성 이름을 명시해야 함"; return false; }
        return true;
    }

    /// <summary>
    /// Get-Help: PATH 안의 스크립트 이름을 주면 매개변수 기본값(param([string]$Password = '…'))이 -Full · -Parameter, 또는 | 뒤의 Format-List · ConvertTo-* 에 나온다 (5.1 실측).
    /// 아는 cmdlet · about_ 주제가 아니면 그런 매개변수와 파이프 없이만
    /// </summary>
    private static bool PsHelpOk(List<PsTok> args, bool alone, out string reason)
    {
        reason = "";
        var topics = new List<string>();
        var details = false;
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind == PsKind.Comma) continue;
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p)) { topics.Add(args[k].Text); continue; }
            var colon = args[k].Text.IndexOf(':');
            var attached = colon >= 0 && colon < args[k].Text.Length - 1;
            if ("name".StartsWith(p, StringComparison.Ordinal)) { if (attached) topics.Add(args[k].Text[(colon + 1)..]); continue; }
            if (p is "detailed" or "examples") continue;
            details = true;   // -Full · -Parameter · 그 밖의 거르는 매개변수와 약어
            if (p == "full") continue;
            if (!attached) k++;
        }
        if (!details && alone || topics.Count == 0 && !details) return true;
        if (topics.Count == 1 && (PsResolve(topics[0]) != null || topics[0].StartsWith("about_", StringComparison.OrdinalIgnoreCase))) return true;
        reason = "Get-Help 의 -Full · -Parameter · 파이프는 아는 cmdlet 이름에만 (스크립트의 매개변수 기본값이 나온다)";
        return false;
    }
}
