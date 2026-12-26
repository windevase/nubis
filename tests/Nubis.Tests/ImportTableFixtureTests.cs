using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;
using Xunit.Abstractions;

namespace Nubis.Tests;

/// <summary>
/// 표 가져오기: 사용자가 실제로 붙여 넣을 법한 표(vCenter · RVTools · AWS 콘솔 · CMDB 엑셀 · 한글 머리글) 묶음.
/// 기대값 한 줄 = "이름|주소|포트|종류|그룹|사용자" (없으면 빈 칸)
/// </summary>
public class ImportTableFixtureTests
{
    private readonly ITestOutputHelper _out;
    public ImportTableFixtureTests(ITestOutputHelper output) => _out = output;

    private static string T(params string[] lines) => string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n";

    public static readonly Dictionary<string, (string Text, string[] Expected)> Fixtures = new()
    {
        ["제목 행이 있는 엑셀 대장"] = (T(
            "서버 목록 (2026)",
            "No | 서버명 | IP | 포트 | 계정 | 그룹",
            "1 | web01 | 10.0.0.1 | 22 | ops | 운영",
            "2 | web02 | 10.0.0.2 | 2222 | ops | 운영"),
            new[] { "web01|10.0.0.1|22|Ssh|운영|ops", "web02|10.0.0.2|2222||운영|ops" }),

        ["제목·작성일·빈 줄 뒤에 머리글"] = (T(
            "■ 전산실 서버 현황 | | | ",
            "작성일 | 2026-11-01 | 작성자 | 홍길동",
            "",
            "순번 | 호스트명 | 사설 IP | 용도",
            "1 | db01 | 192.168.10.11 | 주문 DB",
            "2 | db02 | 192.168.10.12 | 정산 DB"),
            new[] { "db01|192.168.10.11||||", "db02|192.168.10.12||||" }),

        ["데이터 행만 복사 (순번 열)"] = (T(
            "1 | web01 | 10.0.0.1 | 22",
            "2 | web02 | 10.0.0.2 | 22",
            "3 | web03 | 10.0.0.3 | 2200"),
            new[] { "web01|10.0.0.1|22|Ssh||", "web02|10.0.0.2|22|Ssh||", "web03|10.0.0.3|2200|||" }),

        ["데이터 행만 복사 (주소 뒤에 순번·코어 수)"] = (T(
            "web01 | 10.0.0.1 | 101 | 4",
            "web02 | 10.0.0.2 | 102 | 8",
            "web03 | 10.0.0.3 | 103 | 4"),
            new[] { "web01|10.0.0.1||||", "web02|10.0.0.2||||", "web03|10.0.0.3||||" }),

        ["영문 Host·IP·User CSV"] = (
            "Host,IP,User\nweb01,10.0.0.1,ubuntu\nweb02,10.0.0.2,ec2-user\n",
            new[] { "web01|10.0.0.1||||ubuntu", "web02|10.0.0.2||||ec2-user" }),

        ["vCenter VM 목록 (Host = ESXi)"] = (
            "\"Name\",\"State\",\"Host\",\"IP Address\",\"Guest OS\"\n" +
            "\"app01\",\"Powered On\",\"esxi01.corp.local\",\"10.1.0.11\",\"Red Hat Enterprise Linux 9 (64-bit)\"\n" +
            "\"app02\",\"Powered On\",\"esxi01.corp.local\",\"10.1.0.12\",\"Microsoft Windows Server 2022 (64-bit)\"\n" +
            "\"app03\",\"Powered Off\",\"esxi01.corp.local\",\"\",\"Ubuntu Linux (64-bit)\"\n",
            new[] { "app01|10.1.0.11||Ssh||", "app02|10.1.0.12||Rdp||" }),   // app03 은 IP 가 없어 건너뜀 (ESXi 주소로 등록하면 안 됨)

        ["RVTools vInfo"] = (
            "VM,Powerstate,DNS Name,CPUs,Memory,Primary IP Address,Folder,Host,OS according to the configuration file\n" +
            "erp-was1,poweredOn,erp-was1.corp.local,4,8192,10.20.0.5,ERP,esxi-a.corp.local,Rocky Linux (64-bit)\n" +
            "erp-ad1,poweredOn,,2,4096,10.20.0.6,ERP,esxi-a.corp.local,Microsoft Windows Server 2019 (64-bit)\n",
            new[] { "erp-was1|10.20.0.5||Ssh|ERP|", "erp-ad1|10.20.0.6||Rdp|ERP|" }),

        ["AWS 콘솔 CSV"] = (
            "Name,Instance ID,Instance state,Instance type,Public IPv4 DNS,Public IPv4 address,Private IP address,Platform details\n" +
            "bastion,i-0a1,Running,t3.micro,ec2-3-3-3-3.ap-northeast-2.compute.amazonaws.com,3.3.3.3,172.31.0.10,Linux/UNIX\n" +
            "api-1,i-0a2,Running,m7i.large,–,–,172.31.0.21,Linux/UNIX\n",
            new[] { "bastion|3.3.3.3||Ssh||", "api-1|172.31.0.21||Ssh||" }),

        ["CMDB 엑셀 (빈 칸은 -)"] = (T(
            "자산번호 | 이름 | 공인 IP | 사설 IP | 계정 | 점프 | 환경",
            "A-001 | web | - | 10.0.0.1 | - | - | 운영",
            "A-002 | was | – | 10.0.0.2 | deploy | N/A | 운영",
            "A-003 | dns | 없음 | 없음 | - | - | 운영"),
            new[] { "web|10.0.0.1|||운영|", "was|10.0.0.2|||운영|deploy" }),

        ["한글 머리글 (호스트네임·아이디·비번)"] = (T(
            "호스트네임 | IP | 아이디 | 비번 | OS",
            "win-ad | 10.5.0.1 | administrator | P@ssw0rd!23 | Win2019",
            "mail | 10.5.0.2 | root | qwer1234 | CentOS 7"),
            new[] { "win-ad|10.5.0.1||Rdp||administrator", "mail|10.5.0.2||Ssh||root" }),

        ["IP·ID·PW 표"] = (T(
            "IP | ID | PW",
            "10.6.0.1 | root | qwer1234",
            "10.6.0.2 | ubuntu | asdf5678"),
            new[] { "10.6.0.1|10.6.0.1||||root", "10.6.0.2|10.6.0.2||||ubuntu" }),

        ["관리번호가 ID 열인 표"] = (T(
            "ID | 서버명 | 관리 IP | 접속 계정 | SSH 포트",
            "1001 | web01 | 10.7.0.1 | ops | 2022",
            "1002 | web02 | 10.7.0.2 | ops | 2022"),
            new[] { "web01|10.7.0.1|2022|||ops", "web02|10.7.0.2|2022|||ops" }),

        ["계정 칸에 비밀번호를 함께 적은 표"] = (T(
            "서버명 | IP | 계정",
            "a | 10.8.0.1 | root/P@ssw0rd!",
            "b | 10.8.0.2 | root:qwer1234",
            "c | 10.8.0.3 | CORP\\admin / Welcome1",
            "d | 10.8.0.4 | svc@corp.com"),
            new[] { "a|10.8.0.1||||root", "b|10.8.0.2||||root", "c|10.8.0.3||||CORP\\admin", "d|10.8.0.4||||svc@corp.com" }),

        ["sep= 줄이 있는 세미콜론 CSV"] = (
            "sep=;\r\nName;IP;Port\r\nweb01;10.9.0.1;22\r\nweb02;10.9.0.2;2222\r\n",
            new[] { "web01|10.9.0.1|22|Ssh||", "web02|10.9.0.2|2222|||" }),

        ["메모에 세미콜론이 많은 쉼표 CSV"] = (
            "이름,IP,비고\nweb01,10.10.0.1,nginx; php\nweb02,10.10.0.2,nginx; php\nweb03,10.10.0.3,nginx; php\ndb01,10.10.0.4,mysql; redis\n",
            new[] { "web01|10.10.0.1||||", "web02|10.10.0.2||||", "web03|10.10.0.3||||", "db01|10.10.0.4||||" }),

        ["IP 칸에 포트·여러 IP 를 함께 적은 표"] = (T(
            "서버 이름 | IP 주소",
            "a | 10.11.0.1 22",
            "b | 10.11.0.2 2222",
            "c | 10.11.0.3, 10.11.1.3",
            "d | fe80::250:56ff:fe00:1, 10.11.0.4",
            "e | 10. 11. 0. 5"),
            new[] { "a|10.11.0.1|22|Ssh||", "b|10.11.0.2|2222|||", "c|10.11.0.3||||", "d|10.11.0.4||||", "e|10.11.0.5||||" }),

        ["머리글을 못 찾는 비밀번호 표"] = (T(
            "P@ss1234 | 10.12.0.1 | 메일 서버",
            "10.12.0.2 | qwer1234"),
            new[] { "메일 서버|10.12.0.1||||", "10.12.0.2|10.12.0.2||||" }),
    };

    public static IEnumerable<object[]> Names => Fixtures.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Names))]
    public void 실제_표_묶음(string name)
    {
        var (text, expected) = Fixtures[name];
        var r = TableImport.Parse(text);
        var actual = r.Hosts.Select(h => $"{h.Name}|{h.Address}|{h.Port}|{h.Protocol}|{h.Group}|{h.Username}").ToArray();
        _out.WriteLine(string.Join("\n", actual) + "\n경고: " + string.Join(" / ", r.Warnings));
        Assert.Equal(expected, actual);
    }
}
