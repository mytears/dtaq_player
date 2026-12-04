# dtaq_player

.NET Framework 4.8 / WebView2 기반 Windows 플레이어입니다.

## 빌드와 배포

Visual Studio 2022에서 `dtaq_player.sln`을 열고 Debug / Any CPU로 빌드합니다.
출력 위치는 `bin\Debug`입니다. NuGet 패키지가 없다면 먼저 패키지를 복원합니다.

```powershell
& 'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe' .\dtaq_player.sln /t:Build /p:Configuration=Debug '/p:Platform=Any CPU'
```

실행 폴더 구성:

```text
dtaq_player.exe
dtaq_player.exe.config
config.ini
htdocs/
    index.html
    (HTML, JS, CSS, 이미지, MP4, PDF, JSON, SVG, 폰트 등)
```

WebView2 관리 DLL과 x86/x64/ARM64 네이티브 로더를 EXE에 포함합니다.
`runtimes` 폴더나 별도 DLL은 배포하지 않아도 됩니다. 네이티브 로더는 실행 시
`%LOCALAPPDATA%\dtaq_player\native`에 검증 후 추출합니다.
WebView2 Runtime과 .NET Framework 4.8은 대상 PC에 설치되어 있어야 합니다.
Runtime 자동 설치는 하지 않습니다.

최초 빌드 시에만 누락된 `config.ini`와 `htdocs/index.html` 예제를 복사합니다.
기존 실행 폴더의 설정과 웹 콘텐츠를 빌드로 덮어쓰지 않습니다.
소스의 `htdocs/index.html`을 수정했다면 실행 폴더에도 직접 복사하세요.

## 설정

```ini
[SERVER]
webPort=4444
udpPort=5555
udpReceive=false
udPTargetIP=192.168.0.20

[PLAYER]
top=0
left=0
width=960
height=540
webViewZoom=0.5
fullscreen=true
alwaysTop=true
```

- EXE 폴더를 기준으로 `config.ini`와 `htdocs`를 찾습니다. 바로가기의 작업 폴더는 영향을 주지 않습니다.
- `webPort`, `udpPort`: 필수, 1~65535. TCP와 UDP는 별도이므로 두 값은 같아도 됩니다.
- `udpReceive=false`: 송신 장비입니다. 수신 포트는 열지 않고, `udPTargetIP`의 장비로만 전송합니다.
- `udPTargetIP`: 전송 대상 장비의 IPv4 주소입니다. `udpReceive=false`일 때 필수이며 `255.255.255.255`는 사용할 수 없습니다. 수신 장비에서는 생략할 수 있습니다.
- `udpReceive=true`: 지정 UDP 포트에서 수신합니다. 서버 IP를 적을 필요가 없습니다. 이 장비에서도 송신하려면 `udPTargetIP`를 설정해야 합니다. 자신의 송신 메시지는 무시합니다.
- `top`, `left`: 가상 데스크톱의 물리 픽셀 좌표입니다. 왼쪽/위쪽 모니터는 음수 좌표도 가능합니다.
- `width`, `height`: 테두리를 포함한 창 전체의 물리 픽셀 크기입니다. 시작 시 적용하며 DPI 변경 때도 유지합니다.
- `webViewZoom`: 0.25~5.0. Windows DPI/텍스트 확대와 독립적인 콘텐츠 배율입니다.
- `fullscreen=true`: 설정한 위치와 크기를 유지하며 제목 표시줄과 테두리를 없앱니다. 모니터 크기로 자동 확대하지 않습니다.
- `alwaysTop=true`: 1초마다 포커스를 빼앗지 않고 최상위 순서를 재적용합니다. 창이 차지하는 작업표시줄 영역까지 덮을 수 있습니다.
- 종료: `Alt+F4`. 일반 창 모드에서는 닫기 버튼도 사용할 수 있습니다.

테두리 없는 960×540 창에서 `webViewZoom=0.5`이면 웹 영역은 1920×1080 CSS 픽셀입니다.
WebView2 컨트롤러를 직접 호스팅하고, 물리 픽셀 경계 / 고정 렌더링 배율 1 / 설정 ZoomFactor를 사용합니다.
Windows의 150% 배율 등을 다시 곱하지 않습니다. PerMonitorV2로 동작하며 DPI 변경 때 창의 크기도 재적용합니다.
다른 최상위 창이나 UAC 보안 화면보다 항상 위에 표시하는 것은 보장하지 않습니다.

## 웹 연결

송신 함수는 HTML을 실행하기 전에 자동으로 추가됩니다.

```javascript
SetUDPMsg("SEND|안녕하세요");
```

`SEND|` 접두부만 제거하고 나머지 전체를 UTF-8 UDP 페이로드로 전송합니다.
문자열 안의 추가 `|`, 따옴표, 줄바꿈, 이모지도 보존합니다. 빈 문자열도 전송할 수 있습니다.
최대 길이는 UTF-8 기준 65,507바이트입니다. 호출은 비동기 송신 요청이며 원격 도착 확인을 반환하지 않습니다.
비동기 송신 오류는 로그와 웹의 `udp-error` 이벤트로 전달합니다.

```javascript
window.addEventListener("udp-error", event => {
    console.error(event.detail);
});
```

수신하려면 페이지의 전역 함수를 구현합니다.

```javascript
window.SetRevMsg = function (message) {
    console.log("수신:", message);
};
```

수신 데이터는 JSON 메시지로 전달하며 문자열을 JavaScript 코드로 조합하지 않습니다.
페이지 또는 함수가 아직 준비되지 않았으면 대기합니다. 대기 큐는 각 단계에서 최대 1,024개이며 초과하면 오래된 메시지부터 제거합니다.
UDP 수신 즉시 호스트 큐의 크기를 제한하고, UI 타이머가 16ms마다 최대 64개씩 웹에 전달합니다. UI가 바쁜 동안에도 메시지별 UI 작업은 누적하지 않습니다.
최상위 로컬 페이지에서만 브리지가 동작합니다. iframe에서 직접 호출하는 기능은 제공하지 않습니다.
외부 사이트로의 최상위 탐색과 외부 팝업은 차단하며, 로컬 페이지 안의 일반 리소스 요청은 가능합니다.
`SetRevMsg`에서 자동으로 `SetUDPMsg`를 호출하면 여러 PC 사이에 재전송 순환을 만들 수 있으므로 웹에서 필요한 경우에만 송신하세요.

## 같은 PC에서 두 개 실행하기

EXE, EXE.config, config.ini, htdocs를 각각 다른 두 폴더에 두고 설정합니다.

| 설정 | 송신용 | 수신용 |
| --- | --- | --- |
| webPort | 4444 | 4445 |
| udpPort | 5555 | 5555 |
| udpReceive | false | true |
| udPTargetIP | 127.0.0.1 | 생략 |

송신 소켓은 OS가 배정한 임시 출발지 포트를 사용하므로 5555 수신 포트와 충돌하지 않습니다.
같은 PC의 수신 인스턴스가 여러 개면 포트를 공유하지 않고 충돌 오류를 표시합니다.
서로 다른 PC의 수신기들은 동일한 5555 포트를 사용할 수 있습니다.

송신 측은 `udPTargetIP:udpPort`로만 UDP 유니캐스트를 전송합니다. 다른 PC로 보낼 때는 송신 장비의 `udPTargetIP`를 수신 장비의 실제 IPv4 주소로 바꾸세요.
수신 측은 모든 로컬 IPv4 주소의 `udpPort`에서 기다리므로 송신 장비의 IP를 설정하지 않아도 됩니다.
기존 `config.ini`는 빌드 시 덮어쓰지 않으므로, 송신 장비의 설정 파일에도 `udPTargetIP`를 직접 추가해야 합니다.
다른 PC에서 수신하려면 Windows 방화벽과 네트워크가 해당 UDP 수신을 허용해야 합니다.
UDP는 도착·순서·중복 방지를 보장하는 프로토콜이 아닙니다.

## 웹서버

`http://127.0.0.1:webPort/index.html`로 시작하며 로컬 PC에서만 접속할 수 있습니다.
관리자 권한이나 HTTP URL ACL 등록이 필요 없는 TCP 기반 정적 HTTP 서버입니다.

- GET/HEAD, 바이너리 스트리밍, 파일별 Content-Type, 알 수 없는 파일의 octet-stream fallback
- 영상/PDF용 단일 byte-range(206/416), suffix/open-ended range, If-Range
- ETag/Last-Modified 조건부 요청, 동시 연결 최대 64개
- 한글/공백/URL 인코딩 경로와 쿼리 문자열
- htdocs 밖 경로, NTFS 대체 데이터 스트림, 심볼릭 링크/정션 접근 차단
- 다중 range는 전체 200 응답으로 처리

MP4 실제 재생 여부는 포함된 영상/음성 코덱과 PC 환경에도 영향을 받습니다.
기본 예제 HTML은 UDP 송신과 수신 표시를 테스트할 수 있는 페이지입니다.

## 로그와 검증

로그와 브라우저 프로필은 EXE 폴더별로 분리하여
`%LOCALAPPDATA%\dtaq_player\<폴더 경로 해시>`에 저장합니다.
시작 오류 대화상자에 실제 로그 경로를 표시합니다.

빌드 후 다음 검증을 실행할 수 있습니다. 테스트에서 실제 EXE 두 개를 임시 폴더에 실행한 뒤 종료합니다.
테스트 작업 폴더 경로는 콘솔에 출력됩니다.

```powershell
.\Tests\RunTests.ps1
```

INI 오류, 정적 파일 응답과 MIME/range/캐시/경로 차단, UDP 유니캐스트·포트 충돌·자기 메시지 제외,
별도 DLL 없는 실행, 웹 콜백 준비 대기, 실제 두 EXE 사이의 브리지 송수신을 검증합니다.
실제 Windows DPI 배율 변경, 서로 다른 DPI의 모니터 간 이동, 작업표시줄 겹침과 다른 PC 수신은 대상 환경에서 확인하세요.
