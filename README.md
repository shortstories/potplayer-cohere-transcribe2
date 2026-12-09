# PotPlayer Cohere Transcribe 2

**Cohere Transcribe 2 (2B Q8_0, `clean` mode)** speech-to-text integration and Windows Installer (`.msi`) for **PotPlayer**, powered by **[CrispASR](https://github.com/CrispStrobe/CrispASR)**.

팟플레이어의 **"소리로 자막 생성"** (`Whisper-Faster` 슬롯)에 **Cohere Transcribe 2 (2B Q8_0, `clean` 모드)** 를 연동하는 경량 C# Shim 및 `.msi` 설치 패키지입니다.

---

## 특징 (Features)

- **Cohere Transcribe 2 (2B Q8_0, `clean` 모드)**:
  - 한국어·영어·일본어·중국어 등 **14개 언어** 및 **자동 언어 감지(`auto`)** 지원
  - 추임새·불필요한 반복을 정리하는 **`clean` 모드** 기본 적용
  - Cohere Transcribe 2의 네이티브 10ms 단어 타임스탬프(`-ojf`) 기반 자막 분할로 한·일·중·영 전 언어 **정밀 싱크** 및 **UTF-8 BOM** `.srt` 출력(한국어 Windows 팟플레이어 인코딩 깨짐·글자 수 비례 싱크 밀림 방지)
- **GPU 자동 감지 및 장편 영상 배치 가속**:
  - 설치 시 `nvidia-smi`로 GPU 세대와 VRAM을 자동 판별해 최적 CrispASR v0.8.57 런타임(`cuda13` / `cuda` / `cpu`)을 자동 설치하고 `CRISPASR_COHERE_V2_BATCH`(8/16/32)를 설정합니다.
  - **5분(308초) 음성 기준 실측 성능** (`cohere-transcribe-2-q8_0.gguf`, `clean`, `-osrt -sp -ml 70`):
    - **RTX 5090 (`CUDA batch=32`)**: 순수 추론 **2.44초 (`126.3×` 실시간)** / 모델 로딩 포함 **3.81초** → **2시간 영상 약 1분**
    - **i9-13900K (`CPU -t 16`)**: 순수 추론 **20.63초 (`14.9×` 실시간)** / 모델 로딩 포함 **22.53초** → **2시간 영상 약 8분**
- **원큐(One-shot) 자막 생성 + 자동 배치 번역 (`cohere-shim.ini`)**:
  - `translate_mode=hybrid` 설정 시 음성 인식 직후 **LAN OpenAI 호환 LLM 서버**로 30줄씩 병렬 배치 번역하고, LAN 서버가 꺼져 있으면 **단일 CLI(`llama-completion.exe`) + `PLaMo-3-Translate-2B`** 로 자동 폴백해 한 번에 번역 완료된 `.srt`를 출력합니다.
  - 이미 대상 언어(`translate_target=ko` 등)인 영상은 번역을 자동 스킵하며, `translate_api_url`을 비워 두면 `openai-translate.ini` 설정을 자동 재사용합니다.
- **원본 팟플레이어 엔진 안전 백업 & 복원**:
  - 설치 시 기존 `Module\Whisper\Whisper-Faster\whisper-faster.exe`를 `whisper-faster.exe.bak`으로 자동 백업
  - Windows **설정 → 앱(제어판)** 에서 제거하면 원본 `whisper-faster.exe`로 자동 복원
- **초경량 `.msi` (~1 MB)**:
  - Shim, `SetupHelper.exe`, Silero VAD(`ggml-silero-v6.3.0.bin`)만 내장하고, 설치 중 GPU에 맞는 CrispASR 런타임과 `cohere-transcribe-2-q8_0.gguf` (~2.15 GiB)를 `C:\ProgramData\PotPlayerCohereTranscribe2\`에 자동 배치(로컬 캐시가 있으면 재사용)

---

## 설치 및 사용 방법 (Install & Usage)

### 1. MSI 설치
1. [GitHub Releases](https://github.com/shortstories/potplayer-cohere-transcribe2/releases)에서 `PotPlayer-CohereTranscribe2-Setup-1.1.0-x64.msi` 다운로드
2. 더블클릭 후 UAC 관리자 권한 승인 (팟플레이어 경로·GPU 자동 탐지 및 런타임/모델/실시간 번역 플러그인 설치 진행)
3. 비표준 경로 또는 특정 백엔드(`cuda13`, `cuda`, `cpu`)를 강제하려면 명령 프롬프트에서 실행:
   ```cmd
   msiexec /i PotPlayer-CohereTranscribe2-Setup-1.1.0-x64.msi POTPLAYERDIR="D:\PotPlayer" CRISPASRBUILD="cuda13"
   ```

### 2. 팟플레이어에서 실행
1. 팟플레이어 재시작 → 영상 재생 중 **우클릭 → 자막 → 소리로 자막 생성 → 소리로 자막 생성...**
2. **변환 엔진(Whisper AI 엔진)** 에서 **`Whisper-Faster`** 선택
3. **언어**에서 원어 또는 **`자동`** 선택 후 시작
   - 모델 드롭다운(`tiny`, `medium` 등)은 무시되고 항상 Cohere Transcribe 2 (2B Q8_0)로 동작합니다.
   - 참고: *"소리로 자막 생성(실시간)"* 은 내장 `whisper64.dll`을 직접 호출하므로 오프라인 *"소리로 자막 생성..."* 에서만 적용됩니다.

### 3. 실시간 자막 번역 (LAN OpenAI 호환 LLM 서버)
설치 패키지는 `Extension\Subtitle\Translate\SubtitleTranslate - OpenAI Compatible.as` 실시간 번역 플러그인을 함께 설치합니다.

1. 팟플레이어 → **우클릭 → 자막 → 실시간 자막 번역 → 번역 엔진 → `OpenAI 호환 번역 (LAN/LLM)`** 선택
2. **계정 설정**에서 서버 정보 입력:
   - **서버 URL | 모델명**: `http://192.168.0.10:11434/v1 | qwen2.5:14b`
     - Ollama / LM Studio / vLLM / llama-server / OpenAI 등 `/v1/chat/completions` 지원 엔드포인트 모두 호환
     - `| 모델명`을 생략하면 `/v1/models`에서 첫 번째 모델을 자동 감지합니다.
   - **API 키 (선택)**: LAN 로컬 서버는 비워 두어도 됩니다.
3. **실시간 자막 번역 → 항상 사용** 체크 후 **대상 언어(한국어 등)** 선택
   - `<think>...</think>` 추론 블록 제거 및 `enable_thinking: false` 자동 적용(추론형 모델 약 3.4× 가속, 미지원 API는 자동 폴백), 최근 4줄 문맥 유지, 메모리 캐시를 지원합니다.
   - 계정 설정 창 대신 `%APPDATA%\PotPlayerMini64\openai-translate.ini` 또는 `C:\ProgramData\PotPlayerCohereTranscribe2\openai-translate.ini`에 `url=...`, `model=...`, `api_key=...`, `disable_thinking=true`를 미리 적어 두는 파일 설정도 지원합니다.

---

## 설정 커스터마이징 (`cohere-shim.ini`)

설치 후 `C:\ProgramData\PotPlayerCohereTranscribe2\cohere-shim.ini`를 메모장 등으로 수정하면 관리자 권한 없이도 동작을 바꿀 수 있습니다.

| 키 | 기본값 | 설명 |
|---|---|---|
| `use_gpu` | GPU 감지 시 `true` | `true`: CUDA GPU 가속, `false`: CPU 추론 |
| `batch_size` | VRAM ≥20GB: `32`, ≥10GB: `16`, 기타: `8` | `CRISPASR_COHERE_V2_BATCH` 청크 배치 크기 (장편 영상 속도 핵심) |
| `transcript_mode` | `verbatim` | `verbatim`(발화 그대로, 추임새·짧은 대사 보존) 또는 `clean`(추임새 제거) |
| `threads` | CPU 논리 스레드 절반(최대 16) | 추론 스레드 수 |
| `use_vad` | `true` | 내장 Silero VAD v6.3.0 활성화 (무음·BGM 구간 스킵 방지; `vad_model_path`에 `firered`, `webrtc` 등 내장 VAD 이름 지정 가능) |
| `use_word_srt` | `true` | 네이티브 10ms 단어 타임스탬프(`-ojf`) 기반 정밀 SRT 싱크 생성 |
| `extra_args` | `-vp 150 -vsd 1500 -vmsd 15 --frequency-penalty 0.2` | CrispASR 추가 옵션 (`-vp 150`: 패딩 150ms, `-vsd 1500`: 1.5초 침묵 분할, `-vmsd 15`: 최대 15초, `--frequency-penalty 0.2`: 반복 환각 억제; 후처리 반복 루프 자동 제거 병행, `use_word_srt=true`일 때 `-sp`/`-ml` 자동 제거) |
| `default_language` | `auto` | 언어 미지정 시 기본 언어 (`ko`, `en`, `ja`, `auto` 등) |
| `use_fallback` | `false` | `true`로 변경 시 백업된 원본 `whisper-faster.exe.bak` 실행 |
| `translate_mode` | `off` | 원큐 배치 번역 (`off`, `hybrid`, `lan`, `local`) |
| `translate_target` | `ko` | 목표 언어 코드 (`ko`, `en`, `ja`, `zh` 등; 동일 언어는 자동 스킵) |
| `translate_layout` | `translated` | `translated` (번역만), `dual_top` (원문 위), `dual_bottom` (번역 위) |
| `translate_api_url` | `(자동 연동)` | 비워 두면 `%APPDATA%\PotPlayer64\openai-translate.ini` 재사용 |
| `translate_llama_exe` | `C:\ProgramData\PotPlayerCohereTranscribe2\llama\llama-completion.exe` | 로컬 단일 CLI 번역 실행 파일 (`llama.cpp` CUDA/Vulkan) |
| `translate_local_model` | `C:\ProgramData\PotPlayerCohereTranscribe2\models\plamo-3-translate-2b-Q4_K_M.gguf` | 로컬 폴백 번역 모델 (`PLaMo-3-Translate-2B`) |
| `translate_local_batch_size` | `80` | 로컬 단일 CLI 묶음 줄 수 |
| `translate_local_concurrency` | `3` | 로컬 단일 CLI 병렬 워커 수 (RTX 5090 등 고용량 VRAM은 `4` 권장) |
| `log_file` | `C:\ProgramData\PotPlayerCohereTranscribe2\logs\shim.log` | 실행 로그 경로 |

---

## 소스에서 빌드 (Build from Source)

Windows 기본 `.NET Framework 4` (`csc.exe`) 외에 별도 SDK 설치 없이 PowerShell에서 바로 빌드할 수 있습니다. (`build.ps1`이 WiX v3.14와 Silero VAD v6.3.0을 자동으로 내려받습니다.)

```powershell
.\build.ps1
```

---

## 오픈소스 라이선스 및 출처 (Credits & Licenses)

- 본 저장소의 Shim 및 설치 스크립트 코드: **MIT License** ([LICENSE](LICENSE))
- **[CrispStrobe/CrispASR](https://github.com/CrispStrobe/CrispASR)**: 로컬 C++/GGML 추론 엔진 (**MIT License**)
- **[CohereLabs/cohere-transcribe-2.0](https://huggingface.co/CohereLabs/cohere-transcribe-2.0)**: Cohere Transcribe 2 모델 가중치 (**Apache-2.0 License**)
- **[cstr/cohere-transcribe-2.0-GGUF](https://huggingface.co/cstr/cohere-transcribe-2.0-GGUF)**: Cohere Transcribe 2.0 GGUF 변환 가중치
- **[snakers4/silero-vad](https://github.com/snakers4/silero-vad)**: Silero VAD (**MIT License**)
- 팟플레이어 `Whisper-Faster` CLI 슬롯 래퍼 구조는 **[DravenH/crispasr-potplayer](https://github.com/DravenH/crispasr-potplayer)** 프로젝트에서 영감을 받아 Cohere Transcribe 2 및 Windows MSI 패키징에 맞게 새로 작성했습니다.
