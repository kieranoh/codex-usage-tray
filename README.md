# Codex Usage Tray

Windows 작업 표시줄에서 Codex 사용량을 항상 확인할 수 있는 가벼운 네이티브 앱입니다.

- Codex 계정 한도의 잔여율과 다음 초기화 시각
- 현재 작업 컨텍스트의 잔여 토큰과 비율
- 사용할 수 있는 세션 초기화권 수
- 연결된 모든 모니터의 작업 표시줄에 잔여율 배지 표시
- 60초 자동 갱신과 수동 새로고침

## 다른 PC에 설치

### 가장 쉬운 방법

1. 이 저장소를 ZIP으로 내려받거나 Git으로 복제합니다.
2. `setup.cmd`를 두 번 클릭합니다.
3. 설치 중 **바탕화면 바로가기를 만들지** 묻는 질문에 `Y` 또는 `N`으로 답합니다.
4. 실행 여부 질문에 `Y`를 선택하면 바로 시작됩니다.

앱은 `%LOCALAPPDATA%\CodexUsageTray`에 설치됩니다. 저장소 폴더를 나중에 이동하거나 삭제해도 바탕화면 바로가기는 계속 동작합니다.

```powershell
git clone <repository-url>
cd codex-usage-tray
.\setup.cmd
```

### 요구 사항

- Windows 10 또는 Windows 11
- .NET Framework 4.x
- 로그인된 Codex CLI

Codex CLI가 기본 위치에 없다면 `CODEX_TRAY_CODEX` 환경 변수에 `codex.exe`, `codex.cmd`, 또는 `codex.ps1`의 전체 경로를 지정할 수 있습니다.

## 바로 실행

설치하지 않고 현재 폴더에서 실행하려면 `start.cmd`를 두 번 클릭합니다. 처음 실행할 때 자동으로 빌드한 뒤 시작됩니다.

이미 빌드했다면 `dist\CodexUsageTray.exe`를 직접 실행할 수 있습니다.

## 화면과 메뉴

각 모니터의 작업 표시줄에는 `주간 사용량 81% 남음` 형태의 고정 배지와 진행 막대가 표시됩니다. 기본 화면에서는 알림 영역 바로 왼쪽, 보조 화면에서는 작업 표시줄 오른쪽에 배치됩니다.

트레이 아이콘이나 배지를 우클릭하면 상세 사용량, 수동 새로고침, Windows 시작 시 실행 설정, 종료 메뉴가 열립니다.

## 동작 방식

계정 사용량과 초기화권 수는 설치된 Codex CLI의 읽기 전용 `account/rateLimits/read` 요청으로 가져옵니다. 현재 작업 컨텍스트는 `%USERPROFILE%\.codex\sessions`의 로컬 세션 로그에서 읽습니다.

인증 토큰이나 대화 내용은 저장하거나 외부로 전송하지 않습니다.

## 직접 빌드

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

빌드 결과는 `dist\CodexUsageTray.exe`에 생성됩니다.
