using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nubis;

/// <summary>Ansible 인벤토리: 그룹 · 호스트 · 변수 모델과 결과 만들기 (AnsibleInventoryImport 의 일부)</summary>
public static partial class AnsibleInventoryImport
{
    // ───────────────────────── 인벤토리 모델 ─────────────────────────

    private readonly record struct VarValue(string Value, bool Unresolved, bool FromFile = false);

    private sealed class GroupInfo
    {
        public required string Name { get; init; }
        public required int Order { get; init; }
        public Dictionary<string, VarValue> Vars { get; } = new(StringComparer.Ordinal);
        public List<string> Parents { get; } = new();
        public HashSet<string> ParentSet { get; } = new(StringComparer.Ordinal);
        public HashSet<YamlNode> YamlVisited { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private sealed class HostInfo
    {
        public required string Name { get; init; }
        public Dictionary<string, VarValue> Vars { get; } = new(StringComparer.Ordinal);
        /// <summary>직접 속한 그룹 (선언 순서)</summary>
        public List<string> Groups { get; } = new();
        public HashSet<string> GroupSet { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Inventory
    {
        private readonly Dictionary<string, GroupInfo> _groups = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HostInfo> _hosts = new(StringComparer.Ordinal);
        private readonly List<HostInfo> _hostOrder = new();
        private readonly List<string> _warnings = new();
        private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
        private bool _secretSeen, _limitHit, _expansionLimitHit;
        /// <summary>범위 패턴을 펼쳐 만든 이름 수 (전체 합 — MaxExpansions 한도)</summary>
        private int _expanded;

        /// <summary>병합을 푼 변수 매핑의 읽기 결과 (노드 참조 기준 — 공유된 노드를 다시 읽지 않는다)</summary>
        public Dictionary<YamlMappingNode, Dictionary<string, VarValue>> VarCache { get; } = new(ReferenceEqualityComparer.Instance);
        private int _readBudget = MaxReadItems;
        /// <summary>YAML 읽기 예산을 모두 썼는지 (group_vars · host_vars 파일 읽기를 멈추는 기준)</summary>
        public bool ReadBudgetExceeded => _readBudget < 0;

        /// <summary>읽은 항목 수를 예산에서 뺀다. 넘으면 FormatException</summary>
        public void Charge(int items)
        {
            _readBudget -= items;
            if (_readBudget < 0) throw new FormatException(L.T("YAML 인벤토리가 너무 복잡해 읽기를 중단했습니다 (별칭·병합 키 과다)"));
        }

        public void Warn(string message)
        {
            if (_warned.Add(message)) _warnings.Add(message);
        }

        public GroupInfo GetGroup(string name)
        {
            if (!_groups.TryGetValue(name, out var g))
                _groups[name] = g = new GroupInfo { Name = name, Order = _groups.Count };
            return g;
        }

        /// <summary>지금까지 나온 그룹 이름 (사본)</summary>
        public List<string> GroupNames() => _groups.Keys.ToList();

        /// <summary>호스트 이름과 그 호스트 변수 사전 (host_vars 를 덮어쓸 곳)</summary>
        public List<(string Name, Dictionary<string, VarValue> Vars)> HostVarTargets() =>
            _hostOrder.Select(h => (h.Name, h.Vars)).ToList();

        public void AddChild(string parent, string child)
        {
            GetGroup(parent);
            var c = GetGroup(child);
            if (child == AllGroup || child == parent) return;
            if (c.ParentSet.Add(parent)) c.Parents.Add(parent);
        }

        /// <summary>비밀번호는 버리고, 우리가 쓰는 변수만 저장. 템플릿 · 암호화 값은 "해석 안 됨"으로 표시해 둔다</summary>
        public void SetVar(Dictionary<string, VarValue> target, string key, string value, bool tagged)
        {
            if (IsSecret(key)) { _secretSeen = true; return; }
            if (!RelevantVars.Contains(key)) return;
            bool unresolved = tagged || value.Contains("{{", StringComparison.Ordinal) || value.Contains("{%", StringComparison.Ordinal);
            target[key] = new VarValue(value, unresolved);
        }

        public void AddHostPattern(string group, string pattern, List<KeyValuePair<string, string>> vars)
        {
            var dict = new Dictionary<string, VarValue>(StringComparer.Ordinal);
            foreach (var kv in vars) SetVar(dict, kv.Key, kv.Value, tagged: false); // 따옴표는 ShellSplit 가 이미 벗겼다
            AddHostPattern(group, pattern, dict);
        }

        public void AddHostPattern(string group, string pattern, IReadOnlyDictionary<string, VarValue> vars)
        {
            GetGroup(group);
            // 한 패턴은 최대 MaxHosts 개까지만 펼치고, 새 호스트는 전체 한도 안에서만 받는다 (이미 있는 호스트는 다시 세지 않음)
            // 범위가 있는 패턴은 전체 펼침 횟수(MaxExpansions)를 넘으면 더 펼치지 않고, 호스트 한도에 닿은 뒤에도 펼치되 새 호스트는 만들지 않고
            // 이미 있는 호스트만 그룹에 넣는다 (범위 수만 개 × 5000 번 펼치느라 멈추지 않게 MaxExpansions 가 막는다). 범위 없는 패턴은 이름 하나라 그대로 처리
            var hasRange = RangePattern.IsMatch(pattern);
            var limit = MaxHosts;
            if (hasRange)
            {
                var remaining = MaxExpansions - _expanded;
                if (remaining <= 0) { _expansionLimitHit = true; return; }
                limit = Math.Min(MaxHosts, remaining);
            }
            var (names, port, truncated) = ExpandHostPattern(pattern, limit);
            if (hasRange) _expanded += Math.Max(names.Count, truncated ? limit : 1);
            if (truncated) { if (limit < MaxHosts) _expansionLimitHit = true; else _limitHit = true; }
            foreach (var name in names)
            {
                if (!_hosts.TryGetValue(name, out var h))
                {
                    if (_hostOrder.Count >= MaxHosts) { _limitHit = true; continue; }
                    _hosts[name] = h = new HostInfo { Name = name };
                    _hostOrder.Add(h);
                }
                if (h.GroupSet.Add(group)) h.Groups.Add(group);
                // name:port 축약은 호스트 변수 ansible_port 로 (같은 줄의 ansible_port 가 있으면 그것이 이김)
                if (port is int p) h.Vars["ansible_port"] = new VarValue(p.ToString(CultureInfo.InvariantCulture), false);
                foreach (var kv in vars) h.Vars[kv.Key] = kv.Value;
            }
        }

        private static bool IsSecret(string key) =>
            key.StartsWith("ansible_", StringComparison.Ordinal) && key.Contains("pass", StringComparison.OrdinalIgnoreCase);

        // ── 결과 만들기 ──

        private bool Ancestors(string name, HashSet<string> acc, ref int budget)
        {
            var stack = new Stack<string>();
            stack.Push(name);
            while (stack.Count > 0)
            {
                if (--budget < 0) return false;
                var cur = stack.Pop();
                if (!acc.Add(cur) || !_groups.TryGetValue(cur, out var g)) continue;
                for (int i = g.Parents.Count - 1; i >= 0; i--)
                    stack.Push(g.Parents[i]);
            }
            return true;
        }

        /// <summary>"prod / web" 처럼 첫 번째 상위 그룹을 따라 올라간 경로 (all 제외, 최대 MaxDepth 단계)</summary>
        private string GroupPath(string name)
        {
            var parts = new List<string> { name };
            var seen = new HashSet<string>(StringComparer.Ordinal) { name };
            var cur = name;
            while (parts.Count < MaxDepth && _groups.TryGetValue(cur, out var g))
            {
                var parent = g.Parents.FirstOrDefault(p => p != AllGroup && p != UngroupedGroup && !seen.Contains(p));
                if (parent == null) break;
                parts.Add(parent);
                seen.Add(parent);
                cur = parent;
            }
            parts.Reverse();
            var sb = new StringBuilder();
            for (int i = 0; i < parts.Count && sb.Length < ImportMerge.MaxMetadataLength; i++)
            {
                if (i > 0) sb.Append(" / ");
                sb.Append(parts[i]);
            }
            if (sb.Length > ImportMerge.MaxMetadataLength) sb.Length = ImportMerge.MaxMetadataLength;
            return sb.ToString();
        }

        public ImportResult Build()
        {
            var result = ImportResult.Empty();
            var unresolvedKeys = new SortedSet<string>(StringComparer.Ordinal);
            int skippedConn = 0;
            bool multiHop = false, jumpSecret = false;
            var depthCache = new Dictionary<string, int>(StringComparer.Ordinal);
            int DepthOf(string start)
            {
                if (start == AllGroup) return 0;
                if (depthCache.TryGetValue(start, out var cached)) return cached;
                if (!_groups.TryGetValue(start, out var startGroup)) return depthCache[start] = 1;

                var inStack = new HashSet<string>(StringComparer.Ordinal) { start };
                var stack = new Stack<(string Name, GroupInfo Group, int ParentIndex, int Best)>();
                stack.Push((start, startGroup, 0, 1));

                while (stack.Count > 0)
                {
                    var (name, group, idx, best) = stack.Pop();
                    if (idx < group.Parents.Count)
                    {
                        var parent = group.Parents[idx];
                        if (parent == AllGroup)
                        {
                            stack.Push((name, group, idx + 1, Math.Max(best, 1)));
                        }
                        else if (depthCache.TryGetValue(parent, out var pd))
                        {
                            stack.Push((name, group, idx + 1, Math.Max(best, pd + 1)));
                        }
                        else if (!_groups.TryGetValue(parent, out var pg) || !inStack.Add(parent))
                        {
                            stack.Push((name, group, idx + 1, Math.Max(best, 2)));
                        }
                        else
                        {
                            stack.Push((name, group, idx, best));
                            stack.Push((parent, pg, 0, 1));
                        }
                    }
                    else
                    {
                        depthCache[name] = best;
                        inStack.Remove(name);
                    }
                }
                return depthCache[start];
            }

            var allVars = _groups.TryGetValue(AllGroup, out var allGroup) ? allGroup.Vars : EmptyVars;
            var groupPathCache = new Dictionary<string, string>(StringComparer.Ordinal);
            var groupVarsCache = new Dictionary<string, Dictionary<string, VarValue>>(StringComparer.Ordinal);
            var groupAncestorsCache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var jumpCache = new Dictionary<string, (string? Jump, bool MultiHop)>(StringComparer.Ordinal);
            int evalBudget = MaxReadItems;
            bool evalLimitHit = false;

            (string? Jump, bool MultiHop) GetJumpHost(string? args)
            {
                if (string.IsNullOrWhiteSpace(args)) return (null, false);
                if (!jumpCache.TryGetValue(args, out var cached))
                    jumpCache[args] = cached = FindJumpHost(args);
                return cached;
            }

            string GetGroupPath(string g)
            {
                if (!groupPathCache.TryGetValue(g, out var path))
                    groupPathCache[g] = path = GroupPath(g);
                return path;
            }

            Dictionary<string, VarValue>? MergeGroupList(IEnumerable<string> groupNames)
            {
                var withVars = new List<string>();
                foreach (var g in groupNames)
                {
                    if (g != AllGroup && _groups.TryGetValue(g, out var gi) && gi.Vars.Count > 0)
                        withVars.Add(g);
                }
                var dict = new Dictionary<string, VarValue>(StringComparer.Ordinal);
                foreach (var kv in allVars) dict[kv.Key] = kv.Value;
                if (withVars.Count > 0)
                {
                    foreach (var g in withVars.OrderBy(DepthOf).ThenBy(x => x, StringComparer.Ordinal))
                        OverlayGroup(dict, _groups[g].Vars);
                }
                return dict;
            }

            // 단일 그룹 병합 변수 계산: 단일 부모 사슬은 반복적으로 내려가며 한 번씩만 계산해
            // 25,000단계 사슬에 호스트가 여러 그룹에 흩어져 있어도 O(N) 시간·메모리로 끝낸다.
            Dictionary<string, VarValue>? GetGroupMergedVars(string start)
            {
                if (groupVarsCache.TryGetValue(start, out var cached)) return cached;

                var chain = new List<string>();
                var seenInChain = new HashSet<string>(StringComparer.Ordinal);
                var cur = start;
                while (!groupVarsCache.ContainsKey(cur))
                {
                    if (--evalBudget < 0) { evalLimitHit = true; return null; }
                    if (!seenInChain.Add(cur)) break;
                    if (cur == AllGroup || !_groups.TryGetValue(cur, out var gi))
                    {
                        var baseDict = new Dictionary<string, VarValue>(StringComparer.Ordinal);
                        foreach (var kv in allVars) baseDict[kv.Key] = kv.Value;
                        groupVarsCache[cur] = baseDict;
                        break;
                    }
                    if (gi.Parents.Count <= 1)
                    {
                        chain.Add(cur);
                        if (gi.Parents.Count == 0) break;
                        cur = gi.Parents[0];
                        continue;
                    }
                    // 다중 부모(다이아몬드 등): 전체 조상 중 변수가 있는 그룹만 깊이·이름순으로 병합
                    var anc = new HashSet<string>(StringComparer.Ordinal);
                    if (!Ancestors(cur, anc, ref evalBudget)) { evalLimitHit = true; return null; }
                    anc.Remove(AllGroup);
                    groupAncestorsCache[cur] = anc;
                    var mergedMulti = MergeGroupList(anc);
                    if (mergedMulti == null) return null;
                    groupVarsCache[cur] = mergedMulti;
                    break;
                }

                Dictionary<string, VarValue>? curVars = groupVarsCache.TryGetValue(cur, out var cv) ? cv : null;
                if (curVars == null)
                {
                    curVars = new Dictionary<string, VarValue>(StringComparer.Ordinal);
                    foreach (var kv in allVars) curVars[kv.Key] = kv.Value;
                }

                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    var name = chain[i];
                    var gi = _groups[name];
                    if (gi.Vars.Count == 0)
                    {
                        groupVarsCache[name] = curVars;
                    }
                    else
                    {
                        var next = new Dictionary<string, VarValue>(curVars, StringComparer.Ordinal);
                        OverlayGroup(next, gi.Vars);
                        groupVarsCache[name] = next;
                        curVars = next;
                    }
                }
                return groupVarsCache[start];
            }

            foreach (var h in _hostOrder)
            {
                if (evalLimitHit) break;

                // 변수 합치기: all → 그룹(얕은 것부터, 같은 깊이는 이름순 — Ansible 과 같음) → 호스트
                Dictionary<string, VarValue>? baseMerged;
                if (h.Groups.Count == 0)
                {
                    baseMerged = null;
                }
                else if (h.Groups.Count == 1)
                {
                    baseMerged = GetGroupMergedVars(h.Groups[0]);
                    if (evalLimitHit) break;
                }
                else
                {
                    var groups = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var g in h.Groups)
                    {
                        if (!Ancestors(g, groups, ref evalBudget)) { evalLimitHit = true; break; }
                    }
                    if (evalLimitHit) break;
                    groups.Remove(AllGroup);
                    baseMerged = MergeGroupList(groups);
                }

                Dictionary<string, VarValue> merged;
                if (h.Vars.Count == 0 && baseMerged != null)
                {
                    merged = baseMerged;
                }
                else
                {
                    merged = baseMerged != null
                        ? new Dictionary<string, VarValue>(baseMerged, StringComparer.Ordinal)
                        : new Dictionary<string, VarValue>(allVars.Count + h.Vars.Count, StringComparer.Ordinal);
                    if (baseMerged == null)
                        foreach (var kv in allVars) merged[kv.Key] = kv.Value;
                    foreach (var kv in h.Vars) merged[kv.Key] = kv.Value;
                }

                string? Get(string key)
                {
                    if (!merged.TryGetValue(key, out var v)) return null;
                    if (v.Unresolved) { unresolvedKeys.Add(key); return null; }
                    var s = v.Value.Trim();
                    return s.Length == 0 ? null : s;
                }

                var conn = Get("ansible_connection");
                var connName = conn == null ? "ssh" : conn.Substring(conn.LastIndexOf('.') + 1);
                if (NonRemoteConnections.Contains(connName)) { skippedConn++; continue; }
                bool winrm = connName.Equals("winrm", StringComparison.OrdinalIgnoreCase) || connName.Equals("psrp", StringComparison.OrdinalIgnoreCase);

                int? port = null;
                var portText = Get("ansible_port") ?? Get("ansible_ssh_port");
                if (portText != null)
                {
                    if (int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535) port = p;
                    else
                    {
                        var nameShown = h.Name.Length > 253 ? h.Name.Substring(0, 253) + "…" : h.Name;
                        var portShown = portText.Length > 80 ? portText.Substring(0, 80) + "…" : portText;
                        Warn(L.F("포트 값이 올바르지 않아 무시했습니다: {0}", nameShown + " = " + portShown));
                    }
                }

                // 그룹: 직접 속한 그룹 중 가장 깊은 것 (같으면 먼저 선언된 것). ungrouped 는 다른 그룹이 없을 때만
                var direct = h.Groups.Where(g => g != AllGroup).ToList();
                if (direct.Count > 1) direct.RemoveAll(g => g == UngroupedGroup);
                string chosen = UngroupedGroup;
                int best = -1;
                foreach (var g in direct)
                {
                    int d = DepthOf(g);
                    if (d > best) { best = d; chosen = g; }
                }

                List<string>? others = null;
                if (direct.Count > 1)
                {
                    if (!groupAncestorsCache.TryGetValue(chosen, out var chosenAncestors))
                    {
                        chosenAncestors = new HashSet<string>(StringComparer.Ordinal);
                        if (!Ancestors(chosen, chosenAncestors, ref evalBudget)) { evalLimitHit = true; break; }
                        chosenAncestors.Remove(AllGroup);
                        groupAncestorsCache[chosen] = chosenAncestors;
                    }
                    others = direct.Where(g => !chosenAncestors.Contains(g)).ToList();
                }

                var notes = new List<string>();
                if (winrm) notes.Add(port is int wp ? "WinRM :" + wp.ToString(CultureInfo.InvariantCulture) : "WinRM");
                if (others is { Count: > 0 })
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < others.Count && sb.Length < ImportMerge.MaxMetadataLength; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(others[i]);
                    }
                    if (sb.Length > ImportMerge.MaxMetadataLength) sb.Length = ImportMerge.MaxMetadataLength;
                    notes.Add(L.F("다른 그룹: {0}", sb.ToString()));
                }

                string? jump = null;
                if (!winrm)
                {
                    var (j, multi) = GetJumpHost(Get("ansible_ssh_common_args"));
                    if (j == null) (j, multi) = GetJumpHost(Get("ansible_ssh_extra_args"));
                    jump = CleanJump(j, ref jumpSecret);
                    multiHop |= multi;
                }

                result.Hosts.Add(new ImportedHost
                {
                    Name = h.Name,
                    Address = Get("ansible_host") ?? Get("ansible_ssh_host") ?? h.Name,
                    // WinRM 포트(5985/5986)는 RDP 포트가 아니므로 넣지 않는다
                    Port = winrm ? null : port,
                    Protocol = winrm ? Protocol.Rdp : Protocol.Ssh,
                    Group = GetGroupPath(chosen),
                    GroupIsDefault = chosen == UngroupedGroup,
                    Username = Get("ansible_user") ?? Get("ansible_ssh_user"),
                    JumpHost = jump,
                    Os = winrm ? "Windows" : null,
                    Note = notes.Count > 0 ? string.Join(" · ", notes) : null,
                });
            }

            // 점프 서버가 인벤토리의 다른 호스트(이름 · 주소)를 가리키면 그 항목 이름으로 바꾼다 (사용자 · 포트 지정이 없을 때만)
            // 이름 · 주소 → 첫 항목 (호스트 수천 대에서 줄마다 목록을 훑지 않게)
            var byName = new Dictionary<string, ImportedHost>(StringComparer.Ordinal);
            var byAddress = new Dictionary<string, ImportedHost>(StringComparer.Ordinal);
            foreach (var x in result.Hosts)
            {
                byName.TryAdd(x.Name, x);
                byAddress.TryAdd(x.Address, x);
            }
            for (int i = 0; i < result.Hosts.Count; i++)
            {
                var jh = result.Hosts[i].JumpHost;
                if (jh == null || jh.Contains('@') || jh.Contains(':')) continue;
                var target = byName.TryGetValue(jh, out var n) ? n : byAddress.TryGetValue(jh, out var ad) ? ad : null;
                if (target != null && !ReferenceEquals(target, result.Hosts[i])) result.Hosts[i] = result.Hosts[i] with { JumpHost = target.Name };
            }

            var warnings = new List<string>();
            if (_secretSeen) warnings.Add(L.T("인벤토리의 비밀번호(ansible_password 등)는 가져오지 않았습니다. 계정은 Vault 로 지정하세요."));
            if (unresolvedKeys.Count > 0) warnings.Add(L.F("Jinja 템플릿이나 암호화된 값은 해석하지 않고 건너뛰었습니다: {0}", string.Join(", ", unresolvedKeys)));
            if (skippedConn > 0) warnings.Add(L.F("SSH · WinRM 이 아닌 연결 방식(local · docker 등)의 호스트 {0}개는 건너뛰었습니다.", skippedConn));
            if (multiHop) warnings.Add(L.T("다단계 ProxyJump 는 첫 번째 점프 서버만 가져왔습니다."));
            if (jumpSecret) warnings.Add(L.T("점프 서버 표기에 들어 있던 비밀번호는 가져오지 않았습니다."));
            if (_expansionLimitHit) warnings.Add(L.F("호스트 범위 패턴을 펼친 횟수가 {0}개를 넘어 나머지 범위는 건너뛰었습니다.", MaxExpansions));
            if (_limitHit) warnings.Add(L.F("호스트가 {0}개를 넘어 나머지는 가져오지 않았습니다.", MaxHosts));
            if (evalLimitHit) warnings.Add(L.T("YAML 인벤토리가 너무 복잡해 읽기를 중단했습니다 (별칭·병합 키 과다)"));
            warnings.AddRange(_warnings);
            result.Warnings.AddRange(warnings);
            return result;
        }
    }
}
