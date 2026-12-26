using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// 마지막으로 읽거나 저장한 목록의 비밀번호 암호문 (항목 Id → 암호문). 저장으로 사라진 비밀번호(항목 삭제 · 비밀번호 지우기)를 직전 저장본(.bak)에서도
/// 지우는 데 쓴다. 호스트·클라우드 프로필의 .bak 은 실수로 지운 목록을 되찾는 사본이기도 해서, 항목은 두고 비밀번호만 비운다.
/// </summary>
internal sealed class SavedSecrets
{
    private readonly object _gate = new();
    private string? _path;
    private Dictionary<Guid, string> _last = new();

    private static Dictionary<Guid, string> Map(IEnumerable<(Guid Id, string? Cipher)> items)
    {
        var map = new Dictionary<Guid, string>();
        foreach (var (id, cipher) in items)
            if (!string.IsNullOrEmpty(cipher)) map[id] = cipher;
        return map;
    }

    public void Remember(string path, IEnumerable<(Guid Id, string? Cipher)> items)
    {
        lock (_gate) { _path = path; _last = Map(items); }
    }

    /// <summary>저장에 성공한 뒤 부른다. 바꾼 비밀번호(같은 항목에 새 값)는 그대로 두고, 없어진 것만 .bak 에서 지운다</summary>
    public void AfterSave(string path, IEnumerable<(Guid Id, string? Cipher)> items)
    {
        lock (_gate)
        {
            var now = Map(items);
            if (string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
            {
                // 복제한 호스트처럼 다른 항목이 같은 암호문을 아직 쓰면 지우지 않는다
                var inUse = now.Values.ToHashSet(StringComparer.Ordinal);
                var gone = _last.Where(kv => !now.ContainsKey(kv.Key) && !inUse.Contains(kv.Value)).Select(kv => kv.Value).Distinct().ToList();
                if (gone.Count > 0) SafeFile.ScrubBackup(path, gone);
            }
            _path = path;
            _last = now;
        }
    }
}
