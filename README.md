# Waffle Browse

Windows Explorer의 파일 목록 렌더링을 재사용하는 **멀티 패널 WPF 파일 탐색기 래퍼**입니다.
`IExplorerBrowser`를 네이티브로 호스팅해 탐색기 UX의 핵심(아이콘/컨텍스트 메뉴/파일 보기 동작)을 그대로 활용하면서,  
탭 기반 워크플로우와 패널 도킹 기능으로 작업 효율을 높이는 데 초점을 둡니다.

## 주요 기능

- **Windows Shell 통합**
  - `IExplorerBrowser`를 `HwndHost`에 호스팅하여 네이티브 탐색기 뷰를 사용
  - 폴더 이동, 탐색기 상호작용, 컨텍스트 메뉴 흐름을 앱 레벨로 통합
- **멀티 패널 + 탭**
  - 1/2/3/4 패널 레이아웃(예: 2열, 2행, 2x2) 전환
  - 패널별 탭, 주소 표시줄, Back / Forward / Up 이동
  - 탭 바에서 드래그해 같은 패널의 탭 순서를 바꾸거나 다른 패널의 원하는 위치로 이동
  - 화면 분할은 탭 드래그가 아닌 상단 레이아웃 프리셋으로 명시적으로 전환
- **빠른 검색**
  - Waffle 자체 로컬 인덱스로 입력 후 즉시 파일/폴더 검색
  - 현재 사용자 권한으로 접근 가능한 경로만 관리형 파일 열거 API로 색인
  - 검색 입력란에 포커스할 때 활성 탭의 현재 폴더만 필요 시점에 색인
  - 색인 완료 후 `FileSystemWatcher`로 해당 폴더의 실행 중 변경 반영
  - 접근 거부 경로를 건너뛰고 reparse point를 따라가지 않는 최소 권한 설계
  - 활성 탭의 현재 폴더와 하위 폴더만 검색
  - 검색 탭의 가상화 결과 목록을 1초 간격으로 갱신
  - 이름/경로 부분 일치 및 와일드카드, 이름/경로/수정일/크기 정렬 지원
  - 검색어를 지우면 검색 시작 패널의 원래 경로로 복귀
- **네비게이션/입력 동기화**
  - 마우스 버튼(뒤로/앞으로), Backspace, Alt+←/→ 등 탐색 동작 지원
  - Shell 메시지/포커스 키보드 이벤트를 WPF 키 처리와 연동
- **테마**
  - 라이트/다크 토글
  - 앱 리소스 + Shell 창 테마 동기화 적용
- **상태 영속화**
  - 마지막 레이아웃(`layout.json`) 자동 복원
  - UI 설정(`settings.json`) 저장 및 로드
- **테스트 기반 안정성**
  - 레이아웃, 탭 재정렬·패널 간 이동, 탐색 히스토리, 쉘 검색 타깃 구성, 테마/포커스 동작을 위한 Core/App 테스트 프로젝트 구성

## 기술 스택

- **.NET 10 / WPF (net10.0-windows)**
- **C# 14**
- **Windows Shell COM interop**
- Clean architecture-like layering:
  - `src/Waffle.Browse.Core` (도메인/상태/테스트)
  - `src/Waffle.Browse.App` (WPF UI + Shell 호스트 + 사용자 입력 처리)

## 빌드 및 실행

검색은 Waffle 자체 인덱스를 사용합니다. 앱 시작 시 미리 색인하지 않습니다. 검색 입력란을 선택하면 활성 탭의 현재 폴더와 하위 폴더만 색인하며, 다른 탭의 폴더에서 검색을 준비하면 기존 색인 범위를 새 폴더로 교체합니다. 색인 완료 후 실행 중 생성·삭제·이름 변경은 파일시스템 알림으로 반영합니다.

```bash
git clone https://github.com/Dev-Mons/waffle-browse.git
cd waffle-browse
dotnet build
```

```bash
dotnet run --project src/Waffle.Browse.App/Waffle.Browse.App.csproj
```

`build-exe.bat`는 framework-dependent WPF 앱을 디버그 심볼 없이 `publish\win-x64`에 게시합니다. 별도 서비스, helper, 드라이버 또는 관리자 권한은 사용하지 않습니다.

```powershell
.\build-exe.bat
& ".\publish\win-x64\WaffleBrowse.exe"
```

## 진단 로그

앱은 간헐적인 창 비활성화와 Windows Shell 정지를 구분할 수 있도록 저빈도 진단 로그를
`%LOCALAPPDATA%\Waffle Browse\diagnostics`에 기록합니다. 파일 이름은
`app-<UTC 시각>-p<PID>.log` 형식이며 세션당 최대 4 MiB, 최근 10개 세션만 유지합니다.
4 MiB에 도달하면 같은 파일에서 최신 진단 구간을 남기도록 순환합니다.
파일 경로, 검색어, 창 제목은 일반 진단 이벤트에 기록하지 않습니다.

문제가 발생하면 바로 종료하기 전에 약 10초 동안 기다린 뒤 작업 표시줄을 한 번 클릭하고,
앱을 다시 실행한 후 `diagnostics` 폴더에서 문제 시각에 해당하는 이전 세션 로그를 확인합니다.
상세 포커스 추적이 추가로 필요할 때만 아래처럼 기존 opt-in 로그를 켤 수 있습니다.

```powershell
$env:WAFFLE_BROWSE_FOCUS_TRACE = '1'
dotnet run --project src/Waffle.Browse.App/Waffle.Browse.App.csproj
```

상세 포커스 로그는 `%LOCALAPPDATA%\Waffle Browse\focus-trace.log`에 기록됩니다.

색인 범위는 사용자가 검색을 준비한 활성 탭 폴더 하나로 제한됩니다. 앱은 현재 사용자가 정상적으로 접근할 수 없는 항목을 건너뜁니다. 원시 볼륨, MFT/USN, 권한 상승, 보안 설정 변경은 사용하지 않습니다. 자세한 경계는 [안전한 파일 색인 설계](docs/waffle-native-file-index-plan.md)에 정리되어 있습니다.

## 현재 한계 / 향후 계획

- 현재는 Windows 플랫폼 전용 앱입니다.
- 현재 저장/검색 UI는 핵심 워크플로우(탐색/패널/탭/테마/검색)에 집중되어 있으며,
  북마크·작업공간 같은 고급 기능은 별도 단계로 확장될 예정입니다.

## 영어 요약 (English)

**Waffle Browse** is a Windows-first WPF file-explorer wrapper built on top of the native Windows Explorer view.

- Hosts `IExplorerBrowser` directly in WPF, so the native shell experience stays familiar.
- Supports 1~4 panel layouts with tab-based navigation.
- Provides live file and folder search through Waffle's own local index.
- Includes native-style keyboard navigation, focus handling, and dark/light theme switching.
- Persists layout and UI settings locally.
- Covers the core feature set with dedicated test projects for reliability.
