using System;
using System.Threading.Tasks;
using Renci.SshNet.Common;

namespace Nubis;

/// <summary>SFTP 패널: 터미널에서 Ctrl+클릭한 경로 보여 주기 (폴더면 열고, 파일이면 들어 있는 폴더를 열어 고른다)</summary>
public sealed partial class SftpPanel
{
    /// <param name="path">TerminalLinks.NormalizeRemotePath 로 정리한 절대 경로</param>
    public async Task RevealAsync(string path)
    {
        if (_cwd.Length == 0 || _closed) return;
        bool? isDir;
        await _clientLock.WaitAsync();
        try
        {
            var c = await ClientCoreAsync();
            // 링크면 가리키는 대상 기준 (폴더 링크는 폴더처럼 연다)
            isDir = await Task.Run(() =>
            {
                try { return (bool?)c.GetAttributes(path).IsDirectory; }
                catch (SftpPathNotFoundException) { return null; }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowStatus(L.F("경로를 확인하지 못했습니다: {0}\n{1}", FormatRemoteDisplay(path), ex.Message), kind: ToastKind.Warning);
            return;
        }
        catch (OperationCanceledException) { return; }
        finally { _clientLock.Release(); }
        if (_closed) return;
        switch (isDir)
        {
            case true: await NavigateAsync(path); break;
            case false: await NavigateAsync(ParentPath(path), select: path); break;
            default: ShowStatus(L.F("경로가 없습니다: {0}", FormatRemoteDisplay(path)), kind: ToastKind.Warning); break;
        }
    }
}
