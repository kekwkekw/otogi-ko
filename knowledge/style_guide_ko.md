# Otogi Frontier R 한국어 번역 가이드 (초안)

1. **태그·변수 보호**: `{0}`, `{1}`, `%s`, `\n`, `<color=#...>`, `</color>`, `<size=...>` 등 서식 태그와 수치(`protected_format`)는 원형 그대로 유지합니다.
2. **UI·코드 문자열 우선순위**:
   - 버튼·탭·메뉴명은 좁은 Legacy `UnityEngine.UI.Text` 영역에 맞게 간결하게 번역합니다.
   - 시스템 안내/에러 메시지는 자연스러운 해요체/합니다체로 통일합니다.
3. **고유명사·속성명 통일**: [glossary.json](glossary.json) 기준으로 속성(`화/수/목/광/암`), 스킬/강화 용어를 일관되게 유지합니다.
4. **MasterData 루비(`rb`) 필드**:
   - `MMonsters.rb`·`MSpirits.rb`는 일본어 후리가나 정렬/표시용 필드이므로 기본 `publication: "hold"` 상태로 분리 관리합니다.
5. **시나리오 원문 비노출 원칙**:
   - `authoring/ko/scenarios/`에서 작업하되, 런타임 CDN `translations/ko/scenarios/`는 `source_sha256` 해시 키 기반으로 빌드합니다.
