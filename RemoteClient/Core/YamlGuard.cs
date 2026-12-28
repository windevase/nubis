using System;
using System.Collections.Generic;
using System.IO;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Nubis;

/// <summary>
/// 외부에서 받은 YAML(kubeconfig · Ansible 인벤토리)을 YamlStream.Load 에 넘기기 전에 거르는 검사.
/// YamlDotNet 은 중첩이 아주 깊은 입력(`[` 5만 개 등, 1MB 안쪽)에서 StackOverflow 로 프로세스를 죽였고(16.3.0 실측),
/// 별칭을 겹쳐 쓴 컬렉션(`&amp;l2 [*l1, *l1, ...]` 를 단계마다 반복)을 매핑 키로 쓰면 깊이가 얕아도 YamlStream.Load 가 키 해시를
/// 전부 펼쳐 단계마다 ~10배 느려진다(486자 30초). StackOverflow 는 잡을 수 없어서 파싱 전에 검사해야 한다.
/// 텍스트를 직접 훑는 근사는 줄바꿈 문자(CR · U+0085 · U+2028)·블록 스칼라·탭·태그 같은 문법 차이로 계속 우회됐다 →
/// YamlStream.Load 와 같은 <see cref="Parser"/> 의 이벤트를 하나씩 읽으며 검사한다 (Parser 는 재귀 없이 스택으로 동작하므로
/// 깊은 입력에서도 안전하고, 상한을 넘는 순간 끝까지 읽지 않고 거부한다).
/// 거부 대상: 루트 컬렉션 아래 중첩(블록 · 흐름 합계)이 <see cref="MaxDepth"/> 단계를 넘는 입력 (YamlDotNet 자체 한도는 노드 100단계 — 그 전에 막는다) · 별칭이 <see cref="MaxAliases"/> 를 넘는 입력 ·
/// 매핑 키 자리의 컬렉션·별칭 (kubeconfig · Ansible 인벤토리에는 필요 없는 문법이다. 병합 키 `&lt;&lt;: *x` 의 값 자리 별칭은 값이므로 허용) ·
/// 한 문서 안에서 같은 앵커 이름을 다시 정의하는 입력 (`&amp;a` 를 두 번 쓰면 YamlStream 은 별칭을 가장 가까운 앞 정의로 풀지만, 저장할 때는
/// 이름이 같은 두 번째 노드를 첫 번째의 별칭(`*a`)으로 써서 저장본이 화면에 보인 것과 다른 내용이 된다 — 앵커 이름은 문서마다 유일해야 한다).
/// 별칭은 그 자리에 앵커의 노드가 통째로 들어온 것으로 보고 중첩을 센다 — 글로 적힌 깊이는 얕아도 별칭을 한 줄로 이으면(`&amp;l1 [[…[*l0]…]]`, `&amp;l2 [[…[*l1]…]]` …)
/// 읽은 뒤 트리를 따라 내려가는 코드가 수만 단계를 재귀한다(11KB 로 StackOverflow, 실측). 앞에서 정의를 마치지 않은 앵커를 가리키는 별칭도 거부한다:
/// 자기 자신을 담는 노드는 깊이가 끝이 없고, YamlDotNet 은 뒤에 나오는 앵커(문법 위반)도 풀어 주어 그 순서로 쓰면 깊이를 셀 수 없다.
/// 문법 오류는 여기서 판정하지 않는다 — 같은 파서가 Load 에서 같은 오류를 내므로 호출부의 기존 catch 가 그대로 처리한다.
/// </summary>
public static class YamlGuard
{
    /// <summary>입력 문자열 길이 상한 (8MB) — 거대한 주석 폭탄 등으로 파서가 끝없이 돌지 않게</summary>
    public const int MaxChars = 8 * 1024 * 1024;

    /// <summary>루트 컬렉션 아래 컬렉션 중첩(블록 · 흐름 합계, 별칭은 펼친 깊이) 상한. 정상 파일은 10단계 안팎</summary>
    public const int MaxDepth = 64;

    /// <summary>문서 전체 별칭(*이름) 사용 수 상한. 정상 인벤토리는 수십 개 안팎(병합 키 `&lt;&lt;: *x`)</summary>
    public const int MaxAliases = 1000;

    /// <summary>읽는 이벤트 수 상한 (보조) — `[:,:,…]` 1MB 가 약 210만 이벤트를 만든다(실측). 정상 kubeconfig · 인벤토리는 수천 안팎이라 이 값에 닿지 않는다. 비정상적으로 큰 입력이 오래 걸리지 않게</summary>
    public const int MaxEvents = 2_000_000;

    // 스택 항목: 매핑이면 키 차례 · 값 차례, 시퀀스면 InSequence
    private const byte InSequence = 0, ExpectKey = 1, ExpectValue = 2;
    private const int Unfinished = -1;

    /// <summary>위험한 구조면 FormatException (화면에 보이는 문구)</summary>
    public static void Check(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > MaxChars) throw TooBig();

        var stack = new List<byte>();   // 열린 컬렉션 (시퀀스 / 매핑: 키 차례 · 값 차례)
        // 열린 컬렉션마다(stack 과 같은 자리) 지금까지 본 자식의 가장 큰 높이와 앵커 이름. 높이: 스칼라 0, 컬렉션은 자식의 최댓값 + 1
        var heights = new int[MaxDepth + 2];
        var names = new string?[MaxDepth + 2];
        var anchors = new Dictionary<string, int>(StringComparer.Ordinal);   // 현재 문서에서 정의한 앵커 → 높이 (아직 닫히지 않은 컬렉션은 Unfinished)
        int aliases = 0, events = 0;
        try
        {
            var parser = new Parser(new StringReader(text));
            while (parser.MoveNext())
            {
                if (++events > MaxEvents) throw TooBig();
                string? name = null;
                if (parser.Current is Scalar or MappingStart or SequenceStart)
                {
                    var anchor = ((NodeEvent)parser.Current).Anchor;
                    if (!anchor.IsEmpty && !anchors.TryAdd(name = anchor.Value, parser.Current is Scalar ? 0 : Unfinished)) throw DuplicateAnchor(name);
                }
                switch (parser.Current)
                {
                    case Scalar:
                        Child(stack, scalar: true);
                        break;
                    case AnchorAlias alias:
                        if (++aliases > MaxAliases) throw ComplexKey();
                        Child(stack, scalar: false);
                        if (!anchors.TryGetValue(alias.Value.Value, out var height) || height == Unfinished) throw UnknownAlias(alias.Value.Value);
                        if (stack.Count + height > MaxDepth + 1) throw TooDeep();
                        if (stack.Count > 0) heights[stack.Count - 1] = Math.Max(heights[stack.Count - 1], height);
                        break;
                    case MappingStart:
                        Child(stack, scalar: false);
                        Enter(stack, ExpectKey);
                        (heights[stack.Count - 1], names[stack.Count - 1]) = (0, name);
                        break;
                    case SequenceStart:
                        Child(stack, scalar: false);
                        Enter(stack, InSequence);
                        (heights[stack.Count - 1], names[stack.Count - 1]) = (0, name);
                        break;
                    case MappingEnd or SequenceEnd:
                        if (stack.Count == 0) break;
                        var closed = heights[stack.Count - 1] + 1;
                        if (names[stack.Count - 1] is { } own) anchors[own] = closed;
                        stack.RemoveAt(stack.Count - 1);
                        if (stack.Count > 0) heights[stack.Count - 1] = Math.Max(heights[stack.Count - 1], closed);
                        break;
                    case DocumentStart:
                        stack.Clear();
                        anchors.Clear();   // 앵커 이름은 문서마다 따로
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException or ArgumentException)
        {
            // 문법 오류 — YamlStream.Load 가 같은 자리에서 같은 오류를 낸다 (호출부 catch 가 처리). 그 앞의 위험한 구조는 이미 거부했다
        }
    }

    // 새 노드가 시작될 때 부모의 차례를 넘긴다. 매핑의 키 차례에 스칼라가 아닌 노드가 오면 거부
    private static void Child(List<byte> stack, bool scalar)
    {
        if (stack.Count == 0) return;
        int top = stack.Count - 1;
        switch (stack[top])
        {
            case ExpectKey:
                if (!scalar) throw ComplexKey();
                stack[top] = ExpectValue;
                break;
            case ExpectValue:
                stack[top] = ExpectKey;
                break;
        }
    }

    private static void Enter(List<byte> stack, byte state)
    {
        stack.Add(state);
        if (stack.Count > MaxDepth + 1) throw TooDeep();   // 루트 컬렉션은 세지 않는다
    }

    private static FormatException ComplexKey() => new(L.T("YAML 의 복합 키·별칭 키 또는 과도한 별칭은 지원하지 않습니다"));

    private static FormatException TooDeep() => new(L.T("YAML 중첩이 너무 깊습니다"));

    private static FormatException DuplicateAnchor(string name) => new(L.F("YAML 에서 같은 앵커 이름({0})을 두 번 정의할 수 없습니다", Short(name)));

    private static FormatException UnknownAlias(string name) => new(L.F("YAML 별칭(*{0})은 앞에서 정의가 끝난 앵커만 가리킬 수 있습니다", Short(name)));

    /// <summary>오류 문구에 넣을 파일의 글 — 수십만 자가 그대로 창에 들어가면 줄을 나누느라 화면이 멈춘다</summary>
    internal static string Short(string text, int max = 60)
    {
        if (text.Length <= max) return TextSanitizer.OneLine(text);
        if (char.IsHighSurrogate(text[max - 1])) max--;
        return TextSanitizer.OneLine(text[..max]) + "…";
    }

    private static FormatException TooBig() => new(L.T("YAML 이 너무 큽니다"));
}
