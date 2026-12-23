// findstr 인자 해석 — 스위치 글자 묶음(/vf:/ · /ic:abc · /sc:x) 을 findstr 이 읽는 대로 분해한다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>findstr 인자 분해 결과. Ok 가 false 면 해석할 수 없는(알 수 없는 스위치 · 허용하지 않는 값) 모양이다</summary>
    private sealed class FindstrParse
    {
        public bool Ok = true;
        public bool Recursive;      // /s (묶음 안 포함)
        public bool HasDirOption;   // /d: 폴더 지정
        public bool PatternByOpt;   // /c: · /g:
        public List<string> Paths = new();   // 읽을 파일·폴더: /g: /f: /d: 값 + 위치 인자(검색 문자열 제외)
    }

    private const string FindstrFlagLetters = "beblrsixvnmopy";   // 값이 없는 스위치 글자 (findstr /?)
    private static readonly Regex FindstrColorRx = new(@"^[0-9A-Fa-f]{1,2}\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// findstr 은 [/-] 로 시작하는 낱말을 글자 묶음 스위치로 읽는다 — /vf:/ 는 /v + /f:/ (파일 목록을 표준 입력에서) 이다.
    /// 묶음은 b e l r s i x v n m o p y 글자들 + 끝에 값을 받는 c: g: f: d: a: 하나(값은 낱말 끝까지), 또는 off · offline 만 허용한다.
    /// 그 밖의 모양은 Ok=false. g: f: d: 의 값은 비어 있거나 / · - (표준 입력)이면 거부한다.
    /// keepPathLikeFirst: 따옴표를 벗긴 검색어 "/i" 가 스위치로 보여 첫 위치 인자(파일)가 검색어 자리에 들어가는 것을 막는 보수적 해석(보안 검사용)
    /// </summary>
    private static FindstrParse ParseFindstr(List<string> a, bool keepPathLikeFirst)
    {
        var r = new FindstrParse();
        var positional = new List<string>();
        var bareSwitch = false;
        foreach (var x in a)
        {
            if (x.Length < 2 || x[0] is not ('/' or '-')) { positional.Add(x); continue; }
            var body = x[1..];
            var lower = body.ToLowerInvariant();
            if (lower is "off" or "offline") { bareSwitch = true; continue; }
            var hasValue = false;
            for (var j = 0; j < lower.Length; j++)
            {
                var ch = lower[j];
                if (FindstrFlagLetters.IndexOf(ch) >= 0) { if (ch == 's') r.Recursive = true; continue; }
                if (ch is 'c' or 'g' or 'f' or 'd' or 'a' && j + 1 < lower.Length && lower[j + 1] == ':')
                {
                    var val = body[(j + 2)..];
                    hasValue = true;
                    switch (ch)
                    {
                        case 'c':
                            if (val.Length == 0) { r.Ok = false; return r; }
                            r.PatternByOpt = true;
                            break;
                        case 'a':
                            if (!FindstrColorRx.IsMatch(val)) { r.Ok = false; return r; }
                            break;
                        default:
                            // 파일·폴더 값: 빈 값 · / · - 는 표준 입력(파일 목록·검색어 목록을 표준 입력에서)
                            var items = ch == 'd' ? val.Split(';') : new[] { val };
                            if (items.Any(v => v.Length == 0 || v is "/" or "-")) { r.Ok = false; return r; }
                            if (ch == 'g') r.PatternByOpt = true;
                            if (ch == 'd') r.HasDirOption = true;
                            r.Paths.AddRange(items);
                            break;
                    }
                    break;   // 값은 낱말 끝까지
                }
                r.Ok = false;   // 알 수 없는 스위치 글자
                return r;
            }
            if (!hasValue) bareSwitch = true;
        }
        // 첫 위치 인자는 검색 문자열 (/c: · /g: 가 없을 때)
        if (!r.PatternByOpt && positional.Count > 0 && !(keepPathLikeFirst && bareSwitch && LooksLikePath(positional[0]))) positional.RemoveAt(0);
        r.Paths.AddRange(positional);
        return r;
    }
}
