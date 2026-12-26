using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Nubis;

/// <summary>
/// 화면 읽기 프로그램에 보이는 Border. 그냥 Border 는 AutomationPeer 를 만들지 않아 AutomationProperties.Name 을 붙여도 전달되지 않는다
/// (호스트 카드 · 세션 탭 · 그룹 머리글 · 토스트). 요소 수는 Border 와 같다 — peer 는 화면 읽기 프로그램이 물을 때만 만들어진다
/// </summary>
public sealed class PeerBorder : Border
{
    /// <summary>화면 읽기 프로그램이 읽는 종류 (목록 항목 · 탭 · 단추 …)</summary>
    public AutomationControlType ControlType { get; set; } = AutomationControlType.Custom;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(PeerBorder owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => ((PeerBorder)Owner).ControlType;
        protected override string GetClassNameCore() => nameof(PeerBorder);
        protected override bool IsControlElementCore() => true;
    }
}
