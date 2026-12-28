<img src="nubis.png" width="96" align="right"/>

[English](README.md) | **한국어** · 🌐 [홈페이지](https://www.nubis.site/) · 📖 [사용자 가이드](docs/guide.ko.md) · ⬇️ [다운로드](https://github.com/windevase/nubis/releases/latest) · 🛡️ [VirusTotal 검사 결과 (릴리스 설명)](https://github.com/windevase/nubis/releases/latest)

# Nubis

### Handy Remote Client for All Engineers

SSH · RDP · SFTP 를 한 창에서, 클라우드 서버는 이미 목록에, Claude 는 터미널 바로 옆에 — 매일 하는 서버 작업을 편하고 안전하게 한곳에 모은 Windows 원격 접속 클라이언트.

<img src="docs/media/ai-terminal.gif" alt="Claude 에게 접속과 터미널 명령 실행을 요청 — 승인하면 결과를 요약" width="100%">

> 이름: 라틴어 *nubis* = "구름의" + 우리말 "누비다" (여러 클라우드의 서버를 누비며 접속한다)

## 왜 만들었나

Nubis 는 제가 **편하고 안전하게** 쓰려고, 필요한 기능을 하나씩 직접 만든 앱입니다.

매일 SSH 클라이언트, 원격 데스크톱, SFTP 도구를 오가고, 서버 IP 를 찾으려고 클라우드 콘솔 네 곳을 열고, 에러 메시지를 따로 띄운 AI 채팅창에 복사해 붙이곤 했습니다. 그러면서 서버 계정이 평문 설정 파일에 남아 있거나, AI 가 운영 서버에서 무엇을 실행하는지 제대로 확인하지 못하는 것도 늘 마음에 걸렸습니다.

그래서 편한 것은 한곳에 모으고, 위험한 것은 반드시 제 확인을 거치게 만들었습니다. 계정과 서버 목록은 암호화해 저장하고, Claude 가 서버를 바꾸는 작업은 전부 승인 창과 감사 로그를 거치며, 서버의 호스트키가 바뀌면 항상 경고합니다. 지금은 제가 매일 쓰는 도구입니다.

Linux 와 Windows 서버가 섞여 있고 여러 클라우드에 흩어져 있는 환경이라면, 같은 번거로움과 걱정을 덜어 줄 수 있을 겁니다.

## 이런 걸 합니다

**🖥️ 모든 접속을 한 창에서**
SSH 터미널, RDP 데스크톱, 로컬 PowerShell 을 탭으로 나란히 엽니다. 검색창에 `user@host` 만 입력하면 바로 접속되고, `Ctrl+K` 를 누르고 이름·IP·열린 탭·동작 이름 일부를 입력해 방향키로 고른 뒤 Enter 로 실행합니다. 즐겨찾기와 최근 접속 호스트가 맨 위에 있고, 카드·탭·팔레트에는 서버 OS 로고(Ubuntu, Debian, Red Hat, CentOS, Rocky, Alma, Fedora, Amazon Linux, SUSE, Arch, Alpine, Windows)가 보입니다 — 클라우드 이미지·가져오기 정보로, 또는 처음 접속할 때 `/etc/os-release` 를 읽어 알아냅니다. 탭은 순서 바꾸기·이름 바꾸기·다시 연결·한꺼번에 닫기가 되고, 방금 닫은 탭은 `Ctrl+Shift+R` 로 다시 엽니다. 서버 두 대의 로그를 같이 보거나 같은 서버에 셸 두 개를 띄우려면 탭 우클릭 → **오른쪽에 나란히 보기** 로 다른 탭을 고르면 한 화면에 나란히 보이고, 가운데 경계선을 끌어 크기를 바꾸며, 클릭한 쪽에 입력됩니다. 복사·붙여넣기는 Windows Terminal 방식(`Ctrl+C`/`Ctrl+V`)이나 PuTTY · mRemoteNG 방식(선택하면 복사, 우클릭으로 붙여넣기) 중 익숙한 쪽으로 고를 수 있습니다. 화면의 `http(s)` 주소는 `Ctrl`+클릭하면 기본 브라우저로 바로 열리고(`aws sso login` 이 출력하는 로그인 URL 처럼 여러 줄에 걸친 긴 주소도 하나로 인식), `Ctrl+Shift`+클릭하면 주소가 복사되며, 마우스를 올리면 도메인과 사용법이 툴팁으로 보입니다. 서버가 보낸 OSC 8 하이퍼링크도 `Ctrl`+클릭으로 열지만, 보이는 글자와 실제 주소가 다를 수 있어 열기 전에 확인을 받습니다. SSH 탭에서는 화면의 절대 경로(`/var/log/nginx/error.log`, 컴파일 오류의 `/src/app.c:42` 처럼 줄 번호가 붙은 것 포함)를 `Ctrl`+클릭하면 SFTP 패널이 그 폴더로 이동해 파일을 선택합니다(폴더면 그 폴더를 엽니다). ssh-agent 와 `~/.ssh` 기본 키, `known_hosts`, OTP·Push 2단계 인증(답 기억하기), 점프 서버(ProxyJump)까지 OpenSSH 처럼 동작하고, RDP 는 mstsc 기본 설정을 따릅니다 (RD 게이트웨이는 `Default.rdp` 가 아니라 호스트마다 지정합니다). Entra ID(Azure AD) 가입 PC 도 `AzureAD\사용자@도메인` 으로 로그인하고 그 호스트만 NLA 를 끄면 접속됩니다. SSH 호스트에 포트 포워딩(`ssh -L`)을 저장해 두면 탭이 연결될 때마다 서버 뒤의 DB·관리 페이지가 이 PC 의 `127.0.0.1` 포트로 열리고(탭의 SSH 연결을 그대로 써서 다시 로그인·OTP 없음) 탭을 닫으면 닫힙니다. 탭의 ⇄ 버튼에서 열린 포워딩을 보고, 주소를 복사하고, 웹 포트는 브라우저로 열고, 그 탭에만 임시 포워딩을 추가합니다. 옆의 차트 버튼을 누르면 그 탭에 실시간 서버 모니터가 켜져 터미널 위에 CPU · 메모리 · 네트워크 수신/송신이 짧은 그래프와 함께 보입니다 — 탭이 보이는 동안 같은 연결로 2초마다 읽고, 기록은 남기지 않습니다(OpenSSH·Dropbear 서버만 해당). 연속 3번 읽기에 실패하면 멈추고 "다시 시도" 버튼이 보입니다.

<img src="docs/media/palette-connect.gif" alt="Ctrl+K 로 호스트를 찾아 SSH 접속, 같은 연결로 SFTP 패널이 열림" width="100%">

**☁️ 클라우드 서버가 이미 목록에**
이 PC 에 저장된 인증 프로필(AWS 프로필 · Tencent 자격 증명 · GCP ADC · Azure CLI · OCI `~/.oci/config` 프로필 — `oci session authenticate` 브라우저 로그인 또는 API 키)로 AWS · Tencent Cloud · Google Cloud · Azure · Oracle Cloud(OCI) 의 서버를 프로필별로 가져옵니다. 필요할 때·앱을 켤 때·몇 분마다 동기화되어 이름과 IP 는 갱신되고, 직접 바꾼 설정은 그대로 남습니다. 그룹을 우클릭하면 그 그룹 서버 전체를 공인/사설 IP 로 바꾸거나(명령 실행·SFTP·연결 테스트는 호스트에 공인 IP 사용이 켜져 있으면 공인 IP 를 먼저, 아니면 사설 → 공인 순으로 시도) Vault 계정 하나를 한 번에 지정하고, 카드를 `Ctrl`/`Shift`+클릭으로 골라 계정·사용자명·포트·그룹·접속 IP·즐겨찾기·태그를 한꺼번에 편집할 수도 있습니다. 호스트마다 `키=값` 태그(`용도=웹`, `env=prod` 등)를 자유롭게 붙일 수 있고, 카드에 보이고 검색되며 클라우드 동기화는 태그를 건드리지 않습니다.

<img src="docs/media/cloud.gif" alt="프로필 그룹으로 정리된 클라우드 서버와 AWS · Tencent · GCP · Azure · OCI Cloud 페이지" width="100%">

**⎈ 쿠버네티스 클러스터, 인증은 클러스터마다 따로**
Kubernetes 페이지는 클러스터마다 kubeconfig 를 그 클러스터 하나만 담도록 잘라 DPAPI 로 암호화해 따로 저장하므로, 다른 클러스터의 토큰이 섞이지 않습니다. `~/.kube/config`(또는 `KUBECONFIG` 의 여러 파일을 kubectl 규칙대로 합친 것)·파일·붙여 넣은 YAML 에서 context 를 골라 가져오거나(원본 파일은 바꾸지 않음. 인증 파일 참조가 UNC·앱 데이터 폴더·`~/.ssh`·클라우드 자격 파일을 가리키면 가져오지 않고, `tokenFile` 은 kubeconfig 폴더·`~/.kube`·`~/.minikube` 안의 파일만 읽고, 그 밖의 참조 파일(클라이언트 키·인증서)은 민감 위치면 거부하고 아니면 대상 서버와 함께 보여 주고 확인받으며(참조가 많아 확인 창에 다 보일 수 없으면 거부), `exec` 플러그인의 환경 변수 값이 UNC·장치 경로면 거부하고, 같은 앵커 이름을 다시 정의한 YAML 은 거부하고, `exec` 인증 명령이 있으면 명령을 보여 주고 먼저 확인받음), 이미 추가한 클라우드 프로필 중 원하는 것만 골라 EKS · GKE · AKS · OKE · TKE 클러스터를 찾으면(리전은 지정하지 않아도 전 리전을 자동으로 확인) 고른 프로필은 이후 동기화 때 함께 갱신됩니다. 클러스터를 열면 왼쪽에 파드·디플로이먼트·서비스·노드 목록(네임스페이스 선택, 이름 검색, 5초 자동 새로고침), 오른쪽에 `kubectl`·`k9s`·`helm` 이 그 클러스터를 가리키는 PowerShell 이 열립니다. 파드는 더블클릭하면 셸, 우클릭하면 로그·이전 컨테이너 로그·describe·YAML·삭제이고, 디플로이먼트는 `rollout restart` 로 다시 시작합니다. 파드·디플로이먼트·서비스를 우클릭해 **포트 포워딩** 할 수 있습니다: 알려진 포트를 고르면 로컬 포트를 제안하고(같은 번호, 쓰이면 빈 포트), 127.0.0.1 에만 열리며, 터미널 위 목록(`127.0.0.1:8080 → svc/web:80`)에서 주소 복사·브라우저로 열기·중지·다시 시작을 하고, 탭을 닫으면 멈춥니다. 복호화한 kubeconfig 는 탭이나 `kubectl` 이 실행되는 동안에만 현재 Windows 계정만 읽을 수 있는 임시 파일로 둡니다. PC 에 `kubectl` 이 있어야 하고, 클라우드 클러스터는 해당 클라우드의 CLI 나 인증 플러그인도 필요합니다.

**🏢 온프레미스 서버도 한 번에**
`IMPORT` 로 이미 가진 서버 목록을 그대로 가져옵니다 — 엑셀·CSV 붙여넣기(한글·영문 머리글 자동 인식), `~/.ssh/config`(`Include`·`ProxyJump` 포함, UNC·장치 경로 Include 는 건너뜀), mRemoteNG `confCons.xml`(폴더가 그룹으로), Ansible 인벤토리(INI·YAML), Microsoft Entra Domain Services 를 포함한 Active Directory(LDAPS, 현재 Windows 로그인 또는 입력한 계정), 그리고 원격 데스크톱 `.rdp` 파일(여러 개 고르거나 호스트 목록에 끌어다 놓기 — 주소·포트·사용자명(`AzureAD\user@domain` 포함)·RD 게이트웨이·NLA 설정을 옮김. RD 게이트웨이를 거치거나 NLA 를 끈 항목이 있으면 등록 전에 한 번 확인하고, NLA 를 끈 RDP 연결에서는 입력한 계정을 저장하지 않음). 미리보기에서 등록할 서버를 고르고 SSH · RDP 용 Vault 계정을 정하면 되고, 이미 있는 호스트는 알아서 걸러져 두 번 등록되지 않습니다. 비밀번호는 어떤 출처에서도 가져오지 않습니다.

<img src="docs/media/import.gif" alt="엑셀 표를 붙여 넣고 미리 본 뒤 서버 추가" width="100%">

**✦ 터미널 바로 옆의 Claude**
내장 Claude 패널은 지금 보고 있는 탭을 압니다. "이 에러 뭐야?", "Production 그룹 디스크 확인해줘", "이 서버 추가하고 운영 계정 연결해줘" 처럼 말하면 됩니다. 서버를 바꾸는 작업은 모두 승인을 거치고 감사 로그에 남으며, Claude 는 저장된 비밀번호와 키를 읽을 수 없습니다. 호스트·그룹·탭·SFTP 파일·클라우드 프로필·Vault 계정·포트 포워딩·쿠버네티스 클러스터·설정처럼 손으로 하던 일도 Claude 에게 맡길 수 있습니다 — 서버·계정·데이터를 바꾸는 일은 여전히 승인을 기다리고(즐겨찾기 같은 화면 정리는 기록만 남김), 비밀번호는 직접 입력합니다. OTP·Push 인증을 요구하는 서버는 이미 로그인한 탭의 연결로 명령을 실행해 다시 인증하지 않습니다. RDP 탭에서는 Claude 가 원격 화면을 보고 직접 클릭·입력합니다(PowerShell 을 열어 서비스 상태 확인 등) — 3389 만 열린 서버에 유용하고, 연결마다 한 번 승인하면 10분 동안, 글자 입력은 매번 승인하며, 탭 메뉴에서 언제든 멈출 수 있고, 실제 마우스 커서는 움직이지 않습니다(Claude 가 입력하는 동안에는 포커스가 RDP 로 가고 사용자 키 입력은 막힘). "우리 서버 다 가져와줘" 라고 하면 Claude 가 이 PC 의 환경(클라우드 CLI 프로필, `~/.ssh/config`, mRemoteNG, 도메인)을 살펴 클라우드 프로필을 추가하고, 로그인이 필요하면 로그인 창을 띄우고, 온프레미스 목록을 가져옵니다 — 먼저 미리보기를 보여 주고, 등록 전에 한 번 승인을 받습니다.

<img src="docs/media/ai-hosts.gif" alt="Claude 에게 호스트 추가와 즐겨찾기 지정을 요청" width="49%"> <img src="docs/media/ai-settings.gif" alt="Claude 에게 터미널 글꼴을 키워 달라고 요청" width="49%">

**📁 따라다니는 SFTP**
SSH 를 열면 파일 패널이 같은 연결 위에 함께 열리고(OTP 서버도 다시 인증하지 않음), 터미널의 현재 폴더와 사용자까지 따라갑니다 — 터미널에서 `sudo su -` 하면 패널도 root 권한으로 바뀝니다. 그 터미널에서 다시 `ssh` 로 다른 서버에 들어가면 패널은 원래 서버에 머물고 그렇다고 알립니다. 탐색기와 끌어다 놓기로 주고받고, VS Code 로 연 파일은 저장할 때마다 서버에 바로 올라갑니다. 기존 파일을 덮어쓸 때는 임시 파일에 올린 뒤 교체하며 원본 권한(setuid/setgid/sticky 포함)과 소유자를 유지합니다(소유자를 맞출 수 없으면 원본에 직접 덮어씀). SELinux 레이블 · ACL · 확장 속성은 SFTP 로 읽거나 설정할 수 없으므로, 이런 설정에 의존하는 파일을 편집한 뒤에는 `ls -Z` / `getfacl` 로 확인하세요.

**🔑 계정은 Vault 하나로**
여러 서버가 같이 쓰는 사용자명 · 비밀번호 · SSH 키를 한 번 저장합니다. SSH · RDP 기본 계정을 정해 두면 계정을 따로 정하지 않은 모든 호스트가 쓰고, 그룹 우클릭으로 그룹 전체에, 또는 호스트마다 고를 수 있습니다. 비밀번호를 한곳에서 바꾸면 모든 호스트에 적용됩니다.

**🔒 기본이 안전하게**
모든 데이터는 이 PC 에서 Windows DPAPI 로 암호화되어, 다른 PC 나 다른 Windows 계정에서는 열리지 않습니다. 사용 통계 수집은 없습니다. 선택 사항인 시작 화면 로그인(GitHub · Google · Microsoft)을 켜면 계정마다 데이터를 나눕니다.

**🪶 가볍고 Windows 답게**
Mica 를 입힌 Windows 11 Fluent 디자인(Windows 10 에서는 단색 어두운 창)이고, 작업 결과는 토스트로 잠깐 알려 줍니다. 호스트 목록·명령 팔레트·대화상자는 키보드로 다룰 수 있고, 포커스가 눈에 보이며 스크린 리더가 읽을 이름도 붙어 있습니다. 가볍게 유지하는 데도 신경 썼습니다 — 가만히 있을 때 움직이는 애니메이션이 없고, 탭을 닫으면 그 탭이 쓰던 자원을 모두 돌려놓습니다.

**🌐 한국어 · 영어**
처음 실행할 때 언어를 고르고, Settings 에서 언제든 바꿉니다. Claude 도 같은 언어로 답합니다.

## Claude 를 어떻게 통제하나

운영 서버 옆에 AI 를 두려면 무엇을 하는지 보고 멈출 수 있어야 합니다. Claude 패널은 이렇게 연결되어 있습니다.

```mermaid
flowchart LR
    You([사용자]) -- "요청" --> Claude["Claude Code 패널<br/>(내 PC 의 Claude Code)"]
    Claude -- "MCP 도구 호출<br/>127.0.0.1 + 토큰" --> Nubis["Nubis"]
    Nubis -- "승인 창" --> You
    Nubis -- "승인한 뒤에만" --> Servers[("서버")]
    Nubis -- "모든 요청" --> Audit["감사 로그"]
    Secrets[("비밀번호 · 키<br/>DPAPI 암호화")] -- "로그인에만 사용" --> Nubis
    Claude -. "볼 수 없음" .- Secrets
```

- **Claude 는 비밀번호와 키를 받지 않습니다.** 서버 로그인은 Nubis 가 직접 하고, 도구 결과와 로그에는 비밀번호가 들어가지 않습니다.
- **서버·계정·데이터에 영향을 주는 동작은 모두 승인 창을 거치고** `claude_audit.log` 에 남습니다. 예외는 읽기 전용 명령뿐이며, Settings 에서 자동 승인을 켰을 때만 해당합니다 (이때도 기록은 남습니다). 서버를 바꾸지 않고, 스스로 끝나며(`tail -f`·`top`·`watch`·`kubectl -w` 처럼 계속 도는 명령은 승인 창), 외부로 임의 트래픽을 보내지 않고, 비밀값을 출력하지 않는 명령만 자동 승인합니다. 비밀값 출력 조회(`/etc/shadow`, SSH 개인키, 클라우드·kube 자격 파일, `.env`, `printenv`·`Env:` 같은 환경 변수, 셸 기록, `systemctl cat`·속성을 지정하지 않았거나 흔한 상태 속성이 아닌 `systemctl show`, `pip freeze`, `docker inspect`/`history`, `crontab -l` 등)는 승인 창을 띄웁니다. **파일 내용을 읽는 명령은 로그 위치(`/var/log`, `*.log` 파일, Windows 로그 폴더)와 `/proc`·`/sys`·`/etc` 의 정해진 시스템 정보 파일에서만 자동 승인**하고 그 밖의 파일은 승인 창을 띄우며, 레지스트리 조회·허용 목록 밖 WMI 클래스·인쇄 가능한 ASCII 가 아닌 글자가 든 명령도 마찬가지입니다. cmd 에서는 따옴표 밖에 `;` `,` `=` 가 있으면 승인 창을 띄웁니다. PowerShell 은 조회 cmdlet 과 파이프라인 도구의 제한된 형태만, `ping`·`traceroute` 등은 횟수·크기 상한이 있는 형태만 자동 승인합니다. 조회한 값이 명령 인자에 실려 나가지 않도록, 이름을 푸는 명령(`ping`·`dig`·`nslookup`·`Resolve-DnsName` 등)은 대상이 IPv4 주소·`localhost`·`::1`·Nubis 에 등록된 호스트의 주소일 때만 자동 승인하고(그 밖의 IPv6 주소는 승인 창), 200자를 넘는 명령, 인자 글자가 많은 명령(영숫자 100자, PowerShell 140자 초과), 인코딩한 값처럼 보이는 긴 낱말(base64·16진수·액세스 키 모양)이 든 명령은 승인 창을 띄웁니다. 실리는 양을 줄이는 장치이지 완전한 차단은 아닙니다.
- **Windows 명령은 WinRM 으로 실행합니다.** 5986(HTTPS)이 실패하면 5985(HTTP)로 자동 전환하는 것은 사설 주소일 때만이고, 공인 주소로는 HTTPS(5986)만 쓰므로 WinRM HTTPS 리스너를 구성하거나 사설 주소(VPN 등)로 접속하세요.
- **`kubectl` 도 같은 규칙을 따릅니다.** Claude 의 `run_kubectl` 은 승인 창을 거치고 기록에 남으며, 읽기 전용 자동 승인은 `get`·`describe`·`logs`·`top` 같은 명령만 해당하고(`-w`·`get -o yaml/json`·`describe pod` 는 승인 창) Secret 조회는 빠집니다. 클러스터와 인증은 Nubis 에 저장된 값으로 고정되어 `--kubeconfig`·`--server`·`--token` 같은 옵션과 `kubectl config view`, 로컬 파일을 읽고 쓰는 옵션, kubectl 플러그인은 거부합니다.
- **샌드박스가 아니라 안전장치입니다.** 패널은 사용자와 같은 Windows 계정으로 실행되므로, Nubis 는 계정 파일 읽기·DPAPI 복호화·자기 설정 수정을 막는 Claude Code 거부 규칙도 함께 넘깁니다. 실수와 프롬프트 주입을 막는 용도이고, 실제 보호는 암호화와 승인 창입니다.
- **저장된 호스트키와 다르면 항상 경고합니다** (사용자 접속이든 Claude 의 명령이든).

## 시작하기

1. [다운로드](https://github.com/windevase/nubis/releases/latest)에서 `Nubis-<버전>-portable-win-x64.zip` 을 받아 풀고 `Nubis` 폴더의 `Nubis.exe` 를 실행합니다 — 앱 DLL 이 exe 옆에 함께 있으니 폴더째로 두세요. 설치 프로그램도 .NET 설치도 필요 없습니다: Windows 10 / 11 64비트, 그리고 Windows 에 보통 이미 들어 있는 Microsoft Edge WebView2 런타임이면 됩니다.
2. 언어를 고르고 **시작하기** 카드를 따라갑니다: 서버 추가, 클라우드 가져오기, 또는 Claude 에게 안내를 받으세요.
3. Claude 패널을 쓰려면 [Claude Code CLI](https://docs.claude.com/claude-code) 를 설치합니다: `npm install -g @anthropic-ai/claude-code`

모든 기능과 설정, 각 설정이 어떻게 동작하는지는 **[사용자 가이드](docs/guide.ko.md)** 에 있습니다.

## 만든 재료

WPF (.NET 10) · [SSH.NET](https://github.com/sshnet/SSH.NET) (조금 고친 빌드, `third_party/SSH.NET` 참고) · WebView2 위의 [xterm.js](https://xtermjs.org/) · Windows 내장 원격 데스크톱 엔진(`mstscax`) · AWS SDK for .NET·Azure.Identity·Google.Apis.Auth(클라우드 인증) · PC 에 설치된 `kubectl`(쿠버네티스) · YamlDotNet·System.DirectoryServices.Protocols(Ansible·Active Directory 가져오기) · 내장 MCP 서버로 연결한 [Claude Code](https://docs.claude.com/claude-code).

```powershell
.\build.ps1            # Debug 빌드 후 실행
.\build.ps1 test       # 자동 테스트
.\build.ps1 publish    # publish\ (Nubis.exe + DLL, .NET 포함) + dist\ 포터블 zip
```

## 다운로드 확인

배포 파일은 당분간 코드 서명을 하지 않습니다 (무료 서명 프로그램은 어느 정도 알려진 프로젝트가 대상이고, 유료 인증서는 아직 부담이 큽니다). 그래서 처음 실행할 때 Windows SmartScreen 경고가 뜰 수 있습니다. 대신 받은 zip 을 확인하세요. SHA256 값이 [릴리스 페이지](https://github.com/windevase/nubis/releases/latest)의 `SHA256SUMS.txt` 와 같아야 합니다 — 이것은 다운로드가 깨지거나 잘린 것을 잡아 줄 뿐이고, `SHA256SUMS.txt` 가 zip 과 같은 릴리스에 있어 누가 만든 파일인지는 증명하지 못합니다. 그것은 빌드 출처 증명(GitHub CLI)으로 확인합니다 — 이 저장소의 GitHub Actions 워크플로에서 만들어진 파일임을 증명합니다:

```powershell
Get-FileHash .\Nubis-<버전>-portable-win-x64.zip -Algorithm SHA256
gh attestation verify .\Nubis-<버전>-portable-win-x64.zip -R windevase/nubis
```

릴리스에 증명이 없다고 나오면 그 파일은 검증되지 않은 것으로 보세요 — 릴리스 워크플로의 증명 단계는 실패해도 릴리스를 막지 않아 가끔 증명이 없는 릴리스가 있을 수 있습니다.

- 배포 파일은 이 저장소의 소스로 [GitHub Actions](.github/workflows/build.yml) 만 만든다 (`v*` 태그를 푸시하면 테스트·빌드 후 릴리스). 로컬에서 만든 파일은 배포하지 않는다.
- 릴리스 설명마다 `Nubis.exe` 와 포터블 `.zip` 의 VirusTotal 검사 결과 링크가 있다.
- 커밋·리뷰: [windevase](https://github.com/windevase)

## 개인정보

이 프로그램은 사용자(또는 설치·운영하는 사람)가 요청하지 않는 한 어떤 정보도 다른 네트워크 시스템으로 보내지 않는다 (아래의 익명 새 버전 확인은 예외이며 끌 수 있다).

Nubis 가 연결하는 곳은 사용자가 설정한 곳뿐이다: 접속하는 서버, 추가한 쿠버네티스 클러스터 (이 PC 의 `kubectl` 로), 추가한 클라우드 프로필의 API (이 PC 에 저장된 인증 프로필 사용), 시작 화면 로그인에 설정한 OAuth 제공자, 그리고 Claude 패널을 열면 이 PC 에 설치된 Claude Code CLI (사용자 본인 계정으로 Anthropic 과 통신). 또 새 버전을 알려 주려고 하루 한 번 GitHub API (`api.github.com`) 에서 최신 릴리스 번호를 조회한다 — 사용자 정보를 보내지 않는 익명 요청이며 (여느 웹 요청처럼 GitHub 에는 IP 주소만 보인다) Settings → **새 버전 알림** 에서 끌 수 있다. 사용 통계·분석은 없다. 모든 데이터는 `%APPDATA%\Nubis` 에 남는다. 서버·계정·키가 든 파일은 Windows DPAPI 로 암호화하고, `settings.json` 과 로그(Claude 가 실행한 명령 전문이 든 `claude_audit.log`, `error.log`)는 평문이다.

## 라이선스

[MIT License](LICENSE) — 개인·상업 용도 관계없이 자유롭게 사용·수정·배포할 수 있다 (저작권 고지와 라이선스 문구 유지).

포함·사용한 오픈소스 구성요소와 테마 출처는 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), 접근성 현황과 알려진 한계는 [ACCESSIBILITY.md](ACCESSIBILITY.md) 참고.
