# Otogi Frontier R 한국어 패치 CDN · `otogi-ko`

**오토기 프론티어 R (`jp.co.dmm.dmmgames.kms`)** 한국어 현지화 데이터 및 런타임 CDN 저장소입니다.  
[gctrans](https://github.com/kekwkekw/gctrans) · [lilyange-ko](https://github.com/kekwkekw/lilyange-ko)의 검증된 CDN 배포 파이프라인(`authoring/ko` → `translations/ko` + `manifest.json`)을 계승하되, **오토기 프론티어 R 원본 에셋·마스터 테이블 구조**를 중심으로 설계했습니다.

## 저장소 구조

| 경로 | 역할 |
| :--- | :--- |
| `manifest.json` | 런타임 모드(`OtogiMod`)가 읽어가는 루트 CDN 매니페스트 (`sha256` / `bytes` / 통계) |
| `authoring/manifest.json` | `otogi-authoring-v1` 작성 원본 전체 인덱스 |
| `authoring/ko/ui/` | **Phase 1 대상**: APK 정적 프리팹 UI (`apk_ui_prefabs.json`) · IL2CPP 코드 리터럴 (`apk_code_literals.json`) · 동적 패턴/합성 규칙 |
| `authoring/ko/master/` | 원본 CDN `MasterData/*.gz` 11개 텍스트 테이블 1:1 매핑 (`MMonsters`, `MSpirits`, `MSkills`, `MMutationSkills`, `MWeapons`, `MAccessory`, `MItems`, `MMaterials`, `MFoods`, `MTrophies`, `SkillFilters`; 5,000건 초과 테이블은 `part_001.json` 단위로 샤딩) |
| `authoring/ko/scenarios/` | 향후 브라우저/런타임 수집으로 확보하는 H씬(`still`) · 스토리(`adv`) · 키스모드(`kiss`) 대본 |
| `authoring/ko/images/` | UI 이미지 치환 카탈로그 및 가공 PNG |
| `translations/ko/` | `tools/build_otogi_cdn.py`가 `publication: "publish"` 항목만 컴파일해 출력하는 **런타임 CDN 산출물** (`ui.json`, `ui_scoped.json`, `ui_templates.json`, `names.json`, `master.json`, `scenario_index.json`, `scenarios/`, `images.json`) |
| `fonts/` | Legacy `UnityEngine.UI.Text`용 한국어 폰트 (`NotoSansKR-Regular.ttf`, OFL-1.1) |
| `knowledge/` | 용어집 (`glossary.json`) · 번역 스타일 가이드 (`style_guide_ko.md`) |
| `review/` | 전량 추출 리포트 (`extraction_report.json`) 및 검수 상태 |
| `tools/` | 원문 추출기 (`extract_otogi_texts.py`) · 결정론적 CDN 빌더 (`build_otogi_cdn.py`) |

## Strict Zero-Game-Asset Policy
- 게임 바이너리 및 원본 에셋(`.apk`, `.bundle`, `.assets`, `.unityweb`, `.so`, `.dll`, `.key`, `.raw`)은 저장소에 커밋하지 않습니다.
- 런타임 시나리오 파일(`translations/ko/scenarios/**/*.json`)에는 일본어 원문을 노출하지 않고 해시 키(`src_hash`)와 한국어 번역만 수록합니다.

## 빌드 및 갱신 절차

```bash
# 1. 로컬 MasterData + APK에서 원문 증분 추출 (기존 번역 보존)
python tools/extract_otogi_texts.py

# 2. authoring/ko -> translations/ko + manifest.json 결정론적 빌드 및 SHA-256 무결성 검증
python tools/build_otogi_cdn.py
```

## 단계별 번역 로드맵
1. **Phase 0 (완료)**: 정적 텍스트 전량 추출 및 CDN 뼈대 구축
2. **Phase 1 (다음)**: `apk_ui_prefabs.json` + `apk_code_literals.json` (UI·시스템 코드 문자열) 우선 번역 후 `OtogiMod` 실기 테스트
3. **Phase 2**: 핵심 MasterData (`MMonsters`, `MSpirits`, `SkillFilters`, `MItems`, `MWeapons`, `MSkills` 등) 순차 번역
4. **Phase 3**: 런타임 관측 UI/미션 동적 텍스트 및 수집 시나리오(`still`/`adv`/`kiss`) 연동

## 라이선스
- 이 저장소의 자체 도구·스크립트 및 독자 작성 번역 데이터는 **AGPL-3.0-only** ([LICENSE](LICENSE))를 따릅니다.
- `fonts/NotoSansKR-Regular.ttf`는 **SIL Open Font License 1.1 (OFL-1.1)**입니다.
- 게임 원문 및 고유 명칭의 권리는 각 원저작권자에게 있습니다.
