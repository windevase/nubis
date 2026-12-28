using System;
using System.Linq;
using System.Threading.Tasks;

namespace Nubis;

// 터미널 폴더 따라가기: 프롬프트만으로 정할 수 없는 폴더를 서버에 물어 고르기
public partial class SftpPanel
{
    /// <summary>
    /// 후보 중 서버에 실제로 있는 폴더 (FolderCandidates.Pick). 이미 연 연결로만 묻는다 — 연결이 없거나 알 수 없으면 null.
    /// 사용자 전환(RunAsAsync)이 쓰는 중인 연결을 닫지 않게 목록 읽기와 같은 잠금 안에서
    /// </summary>
    internal async Task<string?> PickFolderAsync(FolderCandidates candidates)
    {
        if (_closed) return null;
        await _clientLock.WaitAsync();
        try
        {
            if (_closed || _client is not { IsConnected: true } c) return null;
            return candidates.Pick(await Task.Run(() => candidates.Paths.Select(p =>
            {
                try { return c.GetAttributes(p).IsDirectory; }
                catch { return false; }   // 없거나 볼 수 없음
            }).ToArray()));
        }
        finally { _clientLock.Release(); }
    }
}
