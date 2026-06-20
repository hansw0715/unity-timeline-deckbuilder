using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;          // 하단 타임라인 UI (uGUI)
using UnityEngine.InputSystem; // 새 Input System (프로젝트에 InputSystem_Actions 존재)

// =============================================================
// 시간선 + 헥사 + 사거리/미스 + 화면 렌더링 + 마우스 조준
//
// 씬에 빈 GameObject 만들고 이 스크립트 하나만 붙여 Play.
//  - 플레이어 공격 차례: 사거리 안의 적 헥사를 빨강으로 하이라이트 → 클릭해 대상 선택.
//                       (사거리 footprint 는 노랑으로 같이 표시. 적이 사거리 밖이면 자동 미스)
//  - 플레이어 이동 차례: 갈 수 있는 헥사를 초록으로 하이라이트 → 클릭해 이동.
//  - 적 차례: 규칙대로 자동 (플레이어 자동 조준 / 가까워지는 칸으로 추격).
//  - 화면 클릭 → 헥사 좌표 변환은 Hex.FromPixel (redblobgames pixel-to-hex).
// =============================================================

public class TimelineSchedulerDemo : MonoBehaviour
{
    // ---- 시뮬레이션 튜닝 ----
    const float TIME_WINDOW  = 100f;
    const int   SAFETY_LIMIT = 1000;
    const float STEP_DELAY   = 0.55f; // 적/자동 행동 사이 간격(초)
    const float SLIDE_TIME   = 0.25f; // 이동 슬라이드 연출 시간(초)
    const float WALK_FPS     = 6f;    // 보행 프레임 재생 속도
    const float IDLE_FPS     = 5f;    // 대기 프레임 재생 속도

    // ---- 렌더링/도트 설정 ----
    const int PPU      = 32;
    const int HEX_R_PX = 32;
    float HexSize => HEX_R_PX / (float)PPU;

    const int GRID_Q_MIN = 0, GRID_Q_MAX = 11;
    const int GRID_R_MIN = 0, GRID_R_MAX = 7;

    // 하이라이트 색 (반투명)
    static readonly Color COL_MOVE   = new Color(0.30f, 1.00f, 0.45f, 0.45f); // 이동 가능
    static readonly Color COL_RANGE  = new Color(1.00f, 0.92f, 0.30f, 0.28f); // 공격 사거리
    static readonly Color COL_TARGET = new Color(1.00f, 0.30f, 0.30f, 0.60f); // 조준 가능한 적
    static readonly Color COL_ALLY   = new Color(0.35f, 0.75f, 1.00f, 0.55f); // 시전 가능한 아군(버프 대상)

    Actor player, enemy;
    Transform playerTr, enemyTr;

    // ---- 아트 에셋 (인스펙터에서 끼우면 그걸 쓰고, 비워두면 지금처럼 코드 생성/로드로 폴백) ----
    [Header("아트 에셋 (비우면 코드 생성/로드)")]
    [SerializeField] Sprite hexSprite;     // 헥사 타일
    [SerializeField] Sprite discSprite;    // 원형 토큰(적/폴백)
    readonly List<GameObject> highlights = new List<GameObject>();

    // ---- 플레이어 스프라이트 애니메이션 (idle / walk) ----
    const float PLAYER_SPRITE_H = 2.55f; // 토큰 목표 높이 (HexSize 배수, 비율 유지)
    [SerializeField] Sprite[] _idleFrames; // 대기 프레임 (비우면 Art/player_idle 로드)
    [SerializeField] Sprite[] _walkFrames; // 보행 프레임 (비우면 Art/player_walk 로드)
    bool _playerWalking;                 // 이동 슬라이드 중이면 walk, 아니면 idle
    // 프레임별 표시 배율 캐시 — 텍스처 여백이 달라도 "불투명 캐릭터 높이"를 같게 맞춤.
    readonly Dictionary<Sprite, float> _spriteScale = new Dictionary<Sprite, float>();

    // ---- 하단 타임라인 UI ----
    const int   TL_COUNT  = 8;   // 미리 보여줄 행동 수
    const float TL_CELL   = 110f; // 셀 크기(px, 1920x1080 기준)
    const float TL_GAP    = 12f;
    const float TL_BOTTOM = 28f;
    RectTransform tlRow;
    [Header("UI 아이콘/폰트 (비우면 코드 생성/OS 폰트)")]
    [SerializeField] Sprite atkIcon;       // 공격=삼각
    [SerializeField] Sprite movIcon;       // 이동=마름모
    [SerializeField] Sprite stIcon;        // 상태=원
    [SerializeField] Font uiFont;          // 기본(ASCII) 폰트
    [SerializeField] Font koFont;          // 한글 표시용 폰트 (비우면 OS 폰트 동적 생성)
    Transform popupRoot;             // 데미지/미스 플로팅 텍스트용 오버레이 캔버스
    readonly List<GameObject> tlItems = new List<GameObject>();

    // 타임라인 호버 → 카드 확대 툴팁
    GameObject tooltipGo;
    Text tooltipTitle, tooltipBody;
    readonly List<RectTransform> tlCellRects = new List<RectTransform>();
    readonly List<Upcoming> tlCellInfos = new List<Upcoming>();

    // 호버한 카드의 사거리 범위 깜빡임 미리보기
    readonly List<SpriteRenderer> previewHL = new List<SpriteRenderer>();
    int previewIndex = -1;
    Color previewColor = Color.white;

    // 호버한 카드 주인의 "다음 행동" 표시 (칸 깜빡임 or 끝선 옆 라벨)
    GameObject nextMarkerGo;
    CanvasGroup nextMarkerCg;

    bool _lastHit; // 직전 공격이 명중했는지 (슬로우 타임라인 변동 발동 여부 판단)

    // 왼쪽 아래 "지금 사용 중인 카드" 큰 표시
    GameObject curCardGo;
    Text curCardTitle, curCardBody;
    Image curCardIcon, curCardStrip;

    // 상단 HP 표시 (왼쪽=플레이어 / 오른쪽=적)
    Text hpPlayerText, hpEnemyText;

    // 호버 결과 미리보기 (플레이어가 공격/슬로우 조준 중 대상을 호버할 때)
    bool   _previewActive;
    Actor  _previewTarget;     // HP 델타/상태 미리보기를 보여줄 대상
    int    _previewDealt;      // 예상 데미지(방어 흡수 후)
    int    _previewBlock;      // 예상 방어도 증가(버프 시전 미리보기)
    string _previewStatusTag;  // 상태 미리보기 라벨 (예 "(둔화)", "(독)")
    Actor  _fcPreviewActor;    // 타임라인 미리보기 시간 오프셋 대상
    float  _fcPreviewOffset;   // 적용할 시간 오프셋(슬로우량)
    bool   _slowPreviewShown;  // 타임라인 슬로우 미리보기 표시 중
    Coroutine _previewAnim;    // 미리보기 슬라이드 코루틴(중단 가능)
    readonly List<GameObject> _animTemp = new List<GameObject>(); // 슬라이드용 임시 셀(중단 시 정리)
    bool _buildingAnimTemp;    // 슬라이드 임시 셀 생성 중 (이땐 (+N) 라벨 등록 안 함)
    readonly List<(Text txt, string head, int delta)> _deltaLabels = new List<(Text, string, int)>(); // "t10 (+20)" 깜빡 라벨
    bool _aiming;              // 공격 조준 중 (이때 우클릭=래치, 평소 우클릭=인텐트 고정과 분리)
    bool _outcomeLatched;      // 우클릭으로 결과 미리보기를 고정했는지
    bool _aimSourceMode;       // 나를 우클릭 → 커서를 따라다니는 >>> 모드
    GameObject _aimArrow;      // 나→대상 ">>>" 표시
    readonly List<Transform> _chevrons = new List<Transform>(); // >>> 셰브런 풀

    // 위협 텔레그래프(데미지 경고)
    [SerializeField] Sprite warningSprite;          // 위협 경고 마커 (비우면 코드 생성)
    GameObject _threatMarker;                       // 플레이어 현재 위치 지속 경고 마커
    readonly List<Actor> _pulsedThreats = new List<Actor>(); // 알파 펄스 중인 적(복원용)

    struct Upcoming { public bool isPlayer; public float time; public string cardName; public CardKind kind; public Card card; }

    void Start()
    {
        RunDistanceTests();
        BuildDecks();

        // 인스펙터에 안 끼웠으면(=null/빈 배열) 지금처럼 코드 생성/로드로 폴백.
        if (hexSprite  == null) hexSprite  = MakeHexSprite(HEX_R_PX, PPU, inset: 0.92f);
        if (discSprite == null) discSprite = MakeDiscSprite(Mathf.RoundToInt(HEX_R_PX * 0.58f), PPU);
        if (warningSprite == null) warningSprite = MakeWarningSprite(HEX_R_PX, PPU);
        BuildGrid();
        if (_idleFrames == null || _idleFrames.Length == 0) _idleFrames = LoadFrames("Art/player_idle", "idle").ToArray(); // idle 5fps
        if (_walkFrames == null || _walkFrames.Length == 0) _walkFrames = LoadFrames("Art/player_walk", "walk").ToArray(); // walk 6fps
        Sprite first = _idleFrames.Length > 0 ? _idleFrames[0] : LoadPngSprite("Art/player.png", PPU);
        playerTr = SpawnActor(player, new Color(0.30f, 0.65f, 1.00f), first);
        StartCoroutine(PlayerAnim(playerTr.GetComponent<SpriteRenderer>()));
        enemyTr  = SpawnActor(enemy,  new Color(1.00f, 0.35f, 0.35f)); // 빨강
        SetupCamera();
        BuildPopupCanvas();   // 툴팁/팝업이 쓰는 스크린픽셀 오버레이 캔버스 (먼저 생성)
        BuildTimelineUI();
        BuildCurrentCardPanel(); // 왼쪽 아래 현재 카드 패널 (koFont/아이콘 준비 후)
        BuildHpUI();             // 상단 HP/상태이상 표시

        StartCoroutine(RunGame());
    }

    void BuildDecks()
    {
        // 딜레이 값: 작을수록 자주(빠르게) 돌아온다. (예전 속도값을 100/속도 로 환산해 뒤집음)
        player = new Actor("플레이어", new Hex(0, 0), hp: 30, new List<Card>
        {
            Card.Attack("빠른 일격", 5f,  range: 1, damage: 6),                 // 딜레이 5 (가장 빠름)
            Card.Move  ("전진",     10f, moveRange: 1),
            Card.Attack("슬로우 화살", 12f, range: 4, damage: 3, isSlow: true, slowAmount: 25f),
            Card.State ("방어 태세",  7f,  gainBlock: 5, range: 2),       // 버프: 사거리 2 안 아군(현재 나 자신)
            Card.Move  ("측면 이동",  8f,  moveRange: 2),
        });

        enemy = new Actor("적", new Hex(3, 0), hp: 30, new List<Card>
        {
            Card.Attack("할퀴기",   12f, range: 1, damage: 5),
            Card.Move  ("추격",     17f, moveRange: 1),                         // 딜레이 17 (가장 느림)
            Card.Attack("재빠른 물기", 6f,  range: 2, damage: 4),
            Card.State ("독 분사",   10f, applyPoison: 2, range: 3),      // 디버프: 사거리 3 안 적
        });
    }

    // ================= 게임 루프 (여러 라운드) =================

    IEnumerator RunGame()
    {
        int round = 1;
        while (true)
        {
            yield return RunRound(round);

            // 전투 중(시간 창 전) KO 로 끝났으면 게임 종료.
            if (CheckGameOver()) yield break;

            Settlement(round);

            // 중독 등 정산 피해로 사망했으면 게임 종료.
            if (CheckGameOver()) yield break;

            round++;
            yield return new WaitForSeconds(STEP_DELAY * 2f);
        }
    }

    bool CheckGameOver()
    {
        if (player.IsDead) { GameOver(false); return true; } // 패배: 플레이어 HP 0
        if (enemy.IsDead)  { GameOver(true);  return true; } // 승리: 적 전멸
        return false;
    }

    IEnumerator RunRound(int round)
    {
        var actors = new List<Actor> { player, enemy };

        Debug.Log($"############ 라운드 {round} 시작 (시간 창 0 → {TIME_WINDOW}) ############");
        Debug.Log($"  {player.name} HP {player.hp}(방어 {player.block}/중독 {player.poison}) {player.pos}  /  " +
                  $"{enemy.name} HP {enemy.hp}(방어 {enemy.block}/중독 {enemy.poison}) {enemy.pos}  | 거리 {Hex.Distance(player.pos, enemy.pos)}");
        RefreshTimeline();
        yield return new WaitForSeconds(STEP_DELAY);

        int steps = 0;
        while (steps++ < SAFETY_LIMIT)
        {
            Actor actor = null;
            foreach (var act in actors)
                if (actor == null || act.nextTime < actor.nextTime)
                    actor = act;

            if (actor.nextTime > TIME_WINDOW) break; // 시간 창 종료

            Actor other = (actor == player) ? enemy : player;
            Card  card  = actor.CurrentCard;
            float now   = actor.nextTime;
            float delay = card.Delay;

            Debug.Log(
                $"[t={now,6:0.0}] {actor.name} {actor.pos} → '{card.name}' " +
                $"(딜레이 {delay:0.0})  | 다음 차례 t={now + delay:0.0}");

            ShowCurrentCard(actor, card); // 왼쪽 아래에 지금 쓰는 카드 크게 표시

            bool isPlayer = (actor == player);
            float waited = 0f;

            if (card.kind == CardKind.Move)
            {
                Hex dest;
                if (isPlayer)
                {
                    var reachable = ReachableHexes(actor.pos, card.moveRange, other.pos);
                    Debug.Log($"        · 플레이어 이동 차례: 갈 헥사(초록)를 클릭 ({reachable.Count}칸 가능)");
                    foreach (var h in reachable) AddHighlight(h, COL_MOVE);
                    Hex picked = actor.pos;
                    yield return WaitForHexPick(reachable, h => picked = h, warnOnHover: true);
                    ClearHighlights();
                    dest = picked;
                }
                else
                {
                    dest = EnemyChaseDestination(actor, other, card.moveRange); // 자동 추격
                }

                Hex from = actor.pos;
                actor.pos = dest;
                Debug.Log($"        ↳ 이동! {actor.name} {from} → {actor.pos}  | {other.name}{other.pos} 와 거리 {Hex.Distance(actor.pos, other.pos)}");
                // 플레이어는 "이동 칸 수 × 보행 한 사이클" 만큼 슬라이드 → 1칸=1사이클, 2칸=2사이클.
                int moveSteps = Mathf.Max(1, Hex.Distance(from, dest));
                float md;
                if (isPlayer)
                {
                    float cycle = (_walkFrames != null && _walkFrames.Length > 0)
                        ? _walkFrames.Length / WALK_FPS // 보행 한 사이클 길이(초)
                        : 0.5f / 0.6f;                  // 보행 프레임 없으면 기존 칸당 시간
                    md = moveSteps * cycle;
                    _playerWalking = true;              // 이동 슬라이드 동안 walk 재생
                }
                else md = SLIDE_TIME;
                yield return Slide(ActorTr(actor), PixelOf(actor.pos, -1f), md);
                if (isPlayer) _playerWalking = false;    // 끝나면 idle 복귀
                waited = md;
            }
            else if (card.kind == CardKind.Attack)
            {
                Hex aim;
                if (isPlayer)
                {
                    // 사거리 안 칸(노랑) 표시 + 사거리 안에 적 있으면 빨강 — 자기 타일 제외.
                    var inRange = HexesWithinRange(actor.pos, card.range);
                    inRange.Remove(actor.pos);
                    foreach (var h in inRange) AddHighlight(h, COL_RANGE);
                    if (inRange.Contains(other.pos)) AddHighlight(other.pos, COL_TARGET);

                    // 사거리 안 타일만 클릭 가능(호버 흰색 깜빡임도 그 안에서만, 자동 미스 없음).
                    // 적이 사거리 안에 있으면 그 칸 클릭=명중, 빈 칸 클릭=미스(아무 일 없음).
                    // 적이 사거리 밖이면 적 타일은 애초에 클릭 대상이 아님.
                    Debug.Log($"        · 플레이어 공격 차례: 사거리({card.range}) 안 타일 클릭 (적 우클릭=결과 미리보기 고정)");
                    Hex picked = other.pos;
                    _aiming = true; _outcomeLatched = false;
                    // 호버: 적 타일 위면 결과 미리보기(고정 중이면 호버 무시). 우클릭: 미리보기 고정/해제 토글.
                    yield return WaitForHexPick(inRange, h => picked = h, inRange,
                        onHover: (hh, over) =>
                        {
                            if (_outcomeLatched) return;
                            UpdateAttackOutcomePreview(actor, other, card, (over && hh == other.pos) ? (Hex?)hh : null);
                        },
                        onRightClick: (hh, over) =>
                        {
                            if (_outcomeLatched) // 고정 상태에서 우클릭 → 해제
                            {
                                _outcomeLatched = false;
                                _aimSourceMode = false;
                                DisableOutcomePreview(animate: true);
                            }
                            else if (hh == actor.pos) // 나를 우클릭 → 커서 추적 >>> 토글
                            {
                                _aimSourceMode = !_aimSourceMode;
                            }
                            else if (over && hh == other.pos) // 사거리 안 적 우클릭 → 그 적으로 고정
                            {
                                _aimSourceMode = false;
                                _outcomeLatched = true;
                                EnableOutcomePreview(actor, other, card);
                            }
                        });
                    _aiming = false; _outcomeLatched = false; _aimSourceMode = false;
                    HideAimArrow();
                    DisableOutcomePreview(); // 커밋 시 스냅 정리(직후 실제 연출이 이어짐)
                    aim = picked;
                    ClearHighlights();
                }
                else
                {
                    aim = other.pos; // 적은 플레이어를 자동 조준
                }

                // 연출: 조준한 칸으로 돌진 → 부딪힌 순간 타격(데미지/팝업) → 복귀.
                // (빈 칸/사거리 밖을 조준하면 그쪽으로 헛돌진하고 MISS)
                Hex aimFinal = aim;
                Vector3 home = ActorTr(actor).position;
                Vector3 targetWorld = PixelOf(aimFinal, home.z);
                yield return AttackLunge(ActorTr(actor), home, targetWorld,
                                         () => ResolveAttack(actor, other, card, aimFinal));
                waited = 0.27f;
            }
            else if (card.kind == CardKind.State)
            {
                // 상태 카드: 사거리 안의 대상에게 시전.
                //  · 버프(방어도, targetsAlly) → 아군에게만. 현재 1v1 이라 아군은 자기 자신뿐.
                //  · 디버프(중독)            → 사거리 안의 적에게 (밖이면 미스).
                if (isPlayer)
                {
                    // 사거리 footprint(노랑) + 시전 가능한 대상 강조(아군=파랑 / 적=빨강) — 자기 타일은 버프일 때만.
                    var inRange  = HexesWithinRange(actor.pos, card.range);
                    var targets  = StateTargetTiles(actor, other, card); // 실제로 시전 가능한 칸
                    foreach (var h in inRange) if (h != actor.pos || card.targetsAlly) AddHighlight(h, COL_RANGE);
                    Color tcol = card.targetsAlly ? COL_ALLY : COL_TARGET;
                    foreach (var h in targets) AddHighlight(h, tcol);

                    Debug.Log($"        · 플레이어 상태 차례: {(card.targetsAlly ? "아군" : "적")} 대상 클릭 (사거리 {card.range})");

                    Hex picked = actor.pos;
                    bool chose = false;
                    // 클릭 가능한 칸: 버프는 아군 타일만 / 디버프는 사거리 안 어디나(빈 칸=미스).
                    var clickable = card.targetsAlly ? targets : inRange;
                    yield return WaitForHexPick(clickable, h => { picked = h; chose = true; }, clickable,
                        onHover: (hh, over) => UpdateStateOutcomePreview(actor, other, card, over ? (Hex?)hh : null));
                    ClearStatePreview();
                    ClearHighlights();

                    if (chose) ResolveState(actor, other, card, picked);
                }
                else
                {
                    // 적 자동: 버프는 자신에게, 디버프는 사거리 안일 때만 플레이어에게.
                    Hex aim = card.targetsAlly ? actor.pos : other.pos;
                    ResolveState(actor, other, card, aim);
                }
            }

            // 카드 딜레이만큼 다음 차례 예약 + 덱 진행.
            actor.nextTime += delay;
            actor.actionCount++;
            actor.AdvanceDeck();

            // 슬로우처럼 '상대 타임라인'을 바꾸는 효과는 적용 전후를 비교해 슬라이드로 보여준다.
            if (card.kind == CardKind.Attack && card.isSlow && _lastHit)
            {
                var before = ForecastActions(TL_COUNT);   // 슬로우 적용 직전 (공격자는 이미 재예약됨)
                float t0 = other.nextTime;
                other.nextTime += card.slowAmount;
                Debug.Log($"        ↳ 슬로우! {other.name}의 다음 차례를 t={t0:0.0} → t={other.nextTime:0.0} 로 밀어냄 (딜레이 +{card.slowAmount:0})");
                SpawnPopup(other, "SLOW", new Color(0.7f, 0.85f, 1f), 30);
                var after = ForecastActions(TL_COUNT);    // 슬로우 적용 후
                yield return AnimateTimelineShift(before, after, 0.6f);
            }
            else
            {
                RefreshTimeline(); // 매 행동마다 다시 그림 (실시간 재계산 반영)
            }

            if (other.IsDead)
            {
                Debug.Log($"        ☠ {other.name} HP 0 → 전투불능!");
                break;
            }

            yield return new WaitForSeconds(Mathf.Max(0f, STEP_DELAY - waited));
        }

        ClearHighlights();
        Debug.Log($"------------ 라운드 {round} 전투 종료 (시간 창 또는 KO) ------------");
        Debug.Log($"  {player.name} HP {player.hp} {player.pos} (행동 {player.actionCount}회)  /  " +
                  $"{enemy.name} HP {enemy.hp} {enemy.pos} (행동 {enemy.actionCount}회)");
    }

    // 데미지/명중·미스만 처리(팝업 포함). 슬로우(타임라인 변동)는 명중 여부를 보고
    // 라운드 루프에서 별도로 적용+슬라이드 연출한다.
    void ResolveAttack(Actor actor, Actor other, Card card, Hex aim)
    {
        int  d   = Hex.Distance(actor.pos, aim);
        bool hit = (aim == other.pos) && d <= card.range;
        _lastHit = hit;
        if (hit)
        {
            // 방어도가 데미지를 먼저 흡수.
            int absorbed = Mathf.Min(other.block, card.damage);
            other.block -= absorbed;
            int dealt = card.damage - absorbed;
            other.hp -= dealt;
            string blockMsg = absorbed > 0 ? $" (방어도 {absorbed} 흡수, 남은 방어 {other.block})" : "";
            Debug.Log($"        ↳ 명중! 거리 {d} ≤ 사거리 {card.range}  | {other.name} 에 {dealt} 데미지{blockMsg} → HP {other.hp}");

            if (absorbed > 0) SpawnPopup(other, $"BLOCK {absorbed}", new Color(0.55f, 0.75f, 1f), 32);
            if (dealt > 0)    SpawnPopup(other, $"-{dealt}", new Color(1f, 0.45f, 0.40f), 46);
        }
        else
        {
            string why = (aim != other.pos) ? "빈 칸 조준" : $"거리 {d} > 사거리 {card.range}";
            Debug.Log($"        ↳ 미스! ({why})  | 효과 없음 (시간만 소모)");
            SpawnPopupAtHex(aim, "MISS", new Color(0.9f, 0.9f, 0.95f), 40); // 조준한 칸에 표시
        }
    }

    // 상태 카드가 시전 가능한(대상이 실제로 있는) 칸 집합.
    //  · 버프(아군 대상): 사거리 안의 아군 — 현재 1v1 이라 자기 자신뿐(거리 0 ≤ 사거리).
    //  · 디버프(적 대상): 사거리 안에 적이 있으면 그 칸.
    HashSet<Hex> StateTargetTiles(Actor actor, Actor other, Card card)
    {
        var set = new HashSet<Hex>();
        if (card.targetsAlly)
        {
            if (Hex.Distance(actor.pos, actor.pos) <= card.range) set.Add(actor.pos); // 자기 자신(아군)
        }
        else
        {
            if (!other.IsDead && Hex.Distance(actor.pos, other.pos) <= card.range) set.Add(other.pos);
        }
        return set;
    }

    // 상태 효과 적용(팝업 포함). aim = 시전한 칸.
    //  버프는 아군(자신)에게 방어도, 디버프는 사거리 안 적에게 중독. 빈 칸/사거리 밖이면 미스.
    void ResolveState(Actor actor, Actor other, Card card, Hex aim)
    {
        if (card.targetsAlly)
        {
            // 버프: 아군에게만. 현재 아군은 자신뿐이므로 aim 은 자기 타일.
            Actor ally = (aim == actor.pos) ? actor : null;
            if (ally != null && card.gainBlock > 0)
            {
                ally.block += card.gainBlock;
                Debug.Log($"        ↳ 방어! {ally.name} 방어도 +{card.gainBlock} → {ally.block}");
                SpawnPopup(ally, $"+{card.gainBlock} BLK", new Color(0.55f, 0.75f, 1f), 36);
            }
            return;
        }

        // 디버프(중독): 사거리 안의 적 타일을 정확히 조준해야 명중.
        int  d   = Hex.Distance(actor.pos, aim);
        bool hit = (aim == other.pos) && !other.IsDead && d <= card.range;
        if (hit)
        {
            if (card.applyPoison > 0)
            {
                other.poison += card.applyPoison;
                Debug.Log($"        ↳ 중독! {other.name} 에 중독 +{card.applyPoison} → 스택 {other.poison} (거리 {d} ≤ 사거리 {card.range})");
                SpawnPopup(other, $"+{card.applyPoison} PSN", new Color(0.75f, 0.55f, 1f), 36);
            }
        }
        else
        {
            string why = (aim != other.pos) ? "빈 칸 시전" : $"거리 {d} > 사거리 {card.range}";
            Debug.Log($"        ↳ 미스! ({why})  | 효과 없음 (시간만 소모)");
            SpawnPopupAtHex(aim, "MISS", new Color(0.9f, 0.9f, 0.95f), 40);
        }
    }

    // 상태 카드 호버 시 결과 미리보기 (HP 패널에 방어/중독 증가 표시). hovered==null 이면 끔.
    void UpdateStateOutcomePreview(Actor actor, Actor other, Card card, Hex? hovered)
    {
        if (!hovered.HasValue) { ClearStatePreview(); return; }
        Hex h = hovered.Value;

        if (card.targetsAlly)
        {
            // 아군(자신) 타일 호버 → 방어도 증가 미리보기.
            if (h == actor.pos && card.gainBlock > 0)
            {
                _previewActive = true; _previewTarget = actor;
                _previewBlock = card.gainBlock; _previewDealt = 0; _previewStatusTag = null;
            }
            else ClearStatePreview();
        }
        else
        {
            // 사거리 안 적 타일 호버 → 중독 증가 미리보기.
            if (h == other.pos && Hex.Distance(actor.pos, h) <= card.range && card.applyPoison > 0)
            {
                _previewActive = true; _previewTarget = other;
                _previewStatusTag = $"(독 +{card.applyPoison})"; _previewDealt = 0; _previewBlock = 0;
            }
            else ClearStatePreview();
        }
    }

    void ClearStatePreview()
    {
        _previewActive = false; _previewTarget = null;
        _previewDealt = 0; _previewBlock = 0; _previewStatusTag = null;
    }

    // ================= 라운드 종료 정산 (설계문서) =================

    void Settlement(int round)
    {
        Debug.Log($"============ 라운드 {round} 정산 ============");

        // ① 안 쓴 카드 버리기 (다음 라운드로 안 넘김)
        Debug.Log("  ① 안 쓴 카드 버림 (다음 라운드엔 덱 전체에서 다시 시작)");

        // ② 방어도 초기화
        foreach (var act in new[] { player, enemy })
        {
            if (act.block != 0) Debug.Log($"  ② {act.name} 방어도 {act.block} → 0 초기화");
            else                Debug.Log($"  ② {act.name} 방어도 0 (변화 없음)");
            act.block = 0;
        }

        // ③ 중독 등 지속 데미지 (스택만큼 피해 후 1 감소)
        foreach (var act in new[] { player, enemy })
        {
            if (act.poison > 0)
            {
                act.hp -= act.poison;
                Debug.Log($"  ③ {act.name} 중독 피해 {act.poison} → HP {act.hp} (중독 스택 {act.poison} → {act.poison - 1})");
                SpawnPopup(act, $"-{act.poison} PSN", new Color(0.75f, 0.55f, 1f), 36);
                act.poison -= 1;
            }
            else Debug.Log($"  ③ {act.name} 중독 없음");
        }

        // ④ 덱 리셔플 + 시간선 리셋 (같은 덱 전체에서 다시 시작)
        foreach (var act in new[] { player, enemy })
        {
            act.deckIndex = 0;
            act.nextTime = 0f;
            act.actionCount = 0;
        }
        Debug.Log("  ④ 덱 리셔플 + 시간선 t=0 으로 리셋 → 다음 라운드 준비 완료");
    }

    void GameOver(bool playerWon)
    {
        string msg = playerWon ? "승리! 적 전멸" : "패배! 플레이어 HP 0";
        Debug.Log($"################ 게임 종료 — {msg} ################");
        ClearHighlights();
        ShowBanner(playerWon ? "YOU WIN" : "YOU LOSE",
                   playerWon ? new Color(0.45f, 1f, 0.55f) : new Color(1f, 0.45f, 0.45f));
    }

    void ShowBanner(string text, Color color)
    {
        if (uiFont == null) return;
        var go = new GameObject("GameOverBanner");
        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 100;
        var scaler = go.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);

        var tGo = new GameObject("BannerText");
        var rt = tGo.AddComponent<RectTransform>();
        rt.SetParent(go.transform, false);
        rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(1000, 240);
        var txt = tGo.AddComponent<Text>();
        txt.font = uiFont;
        txt.alignment = TextAnchor.MiddleCenter;
        txt.fontSize = 96;
        txt.color = color;
        txt.text = text;
        txt.horizontalOverflow = HorizontalWrapMode.Overflow;
        txt.verticalOverflow = VerticalWrapMode.Overflow;
    }

    // ================= 후보 헥사 계산 =================

    bool InGrid(Hex h) => h.q >= GRID_Q_MIN && h.q <= GRID_Q_MAX && h.r >= GRID_R_MIN && h.r <= GRID_R_MAX;

    // 그리드 내 모든 헥사 (플레이어가 자유롭게 조준할 수 있는 타일 전체).
    HashSet<Hex> AllGridHexes()
    {
        var set = new HashSet<Hex>();
        for (int q = GRID_Q_MIN; q <= GRID_Q_MAX; q++)
        for (int r = GRID_R_MIN; r <= GRID_R_MAX; r++)
            set.Add(new Hex(q, r));
        return set;
    }

    // from 으로부터 dist ≤ range 인 그리드 내 모든 헥사 (공격 사거리 footprint).
    HashSet<Hex> HexesWithinRange(Hex from, int range)
    {
        var set = new HashSet<Hex>();
        for (int q = GRID_Q_MIN; q <= GRID_Q_MAX; q++)
        for (int r = GRID_R_MIN; r <= GRID_R_MAX; r++)
        {
            var h = new Hex(q, r);
            if (Hex.Distance(from, h) <= range) set.Add(h);
        }
        return set;
    }

    // 이동 가능한 헥사: 1 ≤ dist ≤ moveRange, 그리드 내, 상대가 점유한 칸 제외.
    HashSet<Hex> ReachableHexes(Hex from, int moveRange, Hex blocked)
    {
        var set = new HashSet<Hex>();
        for (int q = GRID_Q_MIN; q <= GRID_Q_MAX; q++)
        for (int r = GRID_R_MIN; r <= GRID_R_MAX; r++)
        {
            var h = new Hex(q, r);
            int d = Hex.Distance(from, h);
            if (d >= 1 && d <= moveRange && h != blocked) set.Add(h);
        }
        return set;
    }

    // 적 자동 이동: 이동 가능한 칸 중 플레이어에게 가장 가까워지는 칸 (없으면 제자리).
    Hex EnemyChaseDestination(Actor self, Actor target, int moveRange)
    {
        Hex best = self.pos;
        int bestDist = Hex.Distance(self.pos, target.pos);
        foreach (var h in ReachableHexes(self.pos, moveRange, target.pos))
        {
            int d = Hex.Distance(h, target.pos);
            if (d < bestDist) { bestDist = d; best = h; }
        }
        return best;
    }

    // ================= 마우스 입력 =================

    // 클릭 대기 → candidates 안의 헥사를 클릭하면 onPick 호출 후 종료.
    // candidates: 클릭으로 선택 가능한 칸. flashSet: 흰색 호버 깜빡임을 띄울 칸(null이면 candidates).
    //  → 공격은 클릭은 아무 데나(미스 감수) 가능하지만, 깜빡임은 사거리 안에서만 뜨게 하려고 분리.
    IEnumerator WaitForHexPick(HashSet<Hex> candidates, Action<Hex> onPick, HashSet<Hex> flashSet = null,
                               bool warnOnHover = false, Action<Hex, bool> onHover = null,
                               Action<Hex, bool> onRightClick = null)
    {
        var flash = flashSet ?? candidates;
        GameObject hover = null;
        SpriteRenderer hsr = null;
        GameObject warnHover = null; // 이동 후보 칸이 위협받는 자리면 띄우는 warning
        while (true)
        {
            bool hasHex = GetMouseHex(out Hex mh);
            bool overCandidate = hasHex && flash.Contains(mh);
            onHover?.Invoke(mh, hasHex && overCandidate); // 결과 미리보기용 호버 알림
            if (onRightClick != null && RightClickPressed()) onRightClick(mh, hasHex && overCandidate);

            // 마우스가 올라간 칸이 깜빡임 허용 집합(=사거리/이동 가능)에 있을 때만 하얗게 깜빡임.
            if (overCandidate)
            {
                if (hover == null)
                {
                    hover = new GameObject("HoverHL");
                    hsr = hover.AddComponent<SpriteRenderer>();
                    hsr.sprite = hexSprite;
                    hsr.sortingOrder = 6; // 사거리 미리보기(4)/클릭 하이라이트(5) 위, 액터(10) 아래
                }
                hover.transform.position = PixelOf(mh, -0.6f);
                float a = Mathf.Lerp(0.25f, 0.85f, Mathf.Sin(Time.time * 9f) * 0.5f + 0.5f);
                hsr.color = new Color(1f, 1f, 1f, a);
            }
            else if (hover != null)
            {
                Destroy(hover); hover = null; hsr = null;
            }

            // 호버 경고: 이동 후보 칸을 가리켰고 그 칸이 위협받는 자리면 warning, 안전하면 끔.
            if (warnOnHover && overCandidate && IsThreatened(mh, out _))
            {
                if (warnHover == null) warnHover = MakeWarningMarker(mh);
                else warnHover.transform.position = PixelOf(mh, -0.7f);
                PulseWarning(warnHover);
            }
            else if (warnHover != null)
            {
                Destroy(warnHover); warnHover = null;
            }

            if (TryGetClickHex(out Hex h) && candidates.Contains(h))
            {
                if (hover != null) Destroy(hover);
                if (warnHover != null) Destroy(warnHover);
                onPick(h);
                yield break;
            }
            yield return null;
        }
    }

    // 현재 마우스 위치가 가리키는 헥사 (클릭 여부와 무관).
    bool GetMouseHex(out Hex hex)
    {
        hex = default;
        if (!GetMouseScreenPos(out Vector2 sp)) return false;
        Vector3 w = Camera.main.ScreenToWorldPoint(new Vector3(sp.x, sp.y, 10f));
        hex = Hex.FromPixel(new Vector2(w.x, w.y), HexSize);
        return true;
    }

    bool TryGetClickHex(out Hex hex)
    {
        hex = default;

        Vector2 sp;
        var mouse = Mouse.current;
        if (mouse != null)
        {
            // 새 Input System
            if (!mouse.leftButton.wasPressedThisFrame) return false;
            sp = mouse.position.ReadValue();
        }
        else
        {
            // 새 Input System 비활성(옛 Input Manager) 대비 폴백
            try
            {
                if (!Input.GetMouseButtonDown(0)) return false;
                sp = Input.mousePosition;
            }
            catch { return false; }
        }

        Vector3 w = Camera.main.ScreenToWorldPoint(new Vector3(sp.x, sp.y, 10f));
        hex = Hex.FromPixel(new Vector2(w.x, w.y), HexSize);
        return true;
    }

    // ================= 화면 구성 =================

    Transform ActorTr(Actor act) => (act == player) ? playerTr : enemyTr;

    Vector3 PixelOf(Hex h, float z)
    {
        Vector2 p = h.ToPixel(HexSize);
        return new Vector3(p.x, p.y, z);
    }

    IEnumerator Slide(Transform tr, Vector3 target, float dur)
    {
        Vector3 start = tr.position;
        float e = 0f;
        while (e < dur)
        {
            e += Time.deltaTime;
            tr.position = Vector3.Lerp(start, target, Mathf.Clamp01(e / dur));
            yield return null;
        }
        tr.position = target;
    }

    // 공격 연출: home 에서 대상 방향으로 확 돌진 → 부딪힌 순간 onImpact() → 제자리 복귀.
    // 사거리가 멀어도 과하지 않게 돌진 거리를 제한(최대 ~2칸).
    IEnumerator AttackLunge(Transform tr, Vector3 home, Vector3 targetWorld, System.Action onImpact)
    {
        Vector3 dir = targetWorld - home;
        float dist = dir.magnitude;
        if (dist > 0.0001f)
        {
            dir /= dist;
            float lunge = Mathf.Min(dist * 0.6f, HexSize * 2.2f);
            yield return Slide(tr, home + dir * lunge, 0.11f); // 빠르게 돌진
        }
        onImpact?.Invoke();                                     // 타격 순간 데미지/팝업
        yield return Slide(tr, home, 0.15f);                   // 복귀
        tr.position = home;
    }

    void AddHighlight(Hex h, Color c)
    {
        var go = new GameObject("Highlight");
        go.transform.position = PixelOf(h, -0.5f);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = hexSprite;
        sr.color = c;
        sr.sortingOrder = 5; // 타일(0) 위, 액터(10) 아래
        highlights.Add(go);
    }

    void ClearHighlights()
    {
        foreach (var g in highlights) Destroy(g);
        highlights.Clear();
    }

    void BuildGrid()
    {
        var root = new GameObject("HexGrid").transform;
        for (int r = GRID_R_MIN; r <= GRID_R_MAX; r++)
        for (int q = GRID_Q_MIN; q <= GRID_Q_MAX; q++)
        {
            var go = new GameObject($"Hex({q},{r})");
            go.transform.SetParent(root);
            go.transform.position = PixelOf(new Hex(q, r), 0f);
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = hexSprite;
            sr.sortingOrder = 0;
            bool dark = ((q + r) & 1) == 0;
            sr.color = dark ? new Color(0.24f, 0.26f, 0.30f) : new Color(0.32f, 0.35f, 0.40f);
        }
    }

    Transform SpawnActor(Actor act, Color color, Sprite customSprite = null)
    {
        var go = new GameObject($"Actor_{act.name}");
        go.transform.position = PixelOf(act.pos, -1f);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sortingOrder = 10;

        if (customSprite != null)
        {
            // 이미지 토큰: 원색 그대로(흰 틴트) + 캐릭터 높이 기준 크기 조정(비율 유지).
            sr.sprite = customSprite;
            sr.color = Color.white;
            go.transform.localScale = Vector3.one * SpriteScale(customSprite);
        }
        else
        {
            sr.sprite = discSprite;
            sr.color = color;
        }
        return go.transform;
    }

    // 프로젝트 Assets 안의 PNG 를 런타임에 스프라이트로 로드(코드 생성 방식과 동일, Point 필터).
    Sprite LoadPngSprite(string relativePath, int ppu)
    {
        string path = System.IO.Path.Combine(Application.dataPath, relativePath);
        if (!System.IO.File.Exists(path)) { Debug.LogWarning($"이미지 없음: {path}"); return null; }
        var bytes = System.IO.File.ReadAllBytes(path);
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        tex.LoadImage(bytes); // PNG 크기에 맞춰 자동 리사이즈
        return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), ppu);
    }

    // Assets/<folderRel>/<prefix>_000.png ... 순서대로 로드 (없을 때까지).
    List<Sprite> LoadFrames(string folderRel, string prefix)
    {
        var list = new List<Sprite>();
        for (int i = 0; ; i++)
        {
            string rel = $"{folderRel}/{prefix}_{i:000}.png";
            if (!System.IO.File.Exists(System.IO.Path.Combine(Application.dataPath, rel))) break;
            var s = LoadPngSprite(rel, PPU);
            if (s == null) break;
            list.Add(s);
        }
        return list;
    }

    // 상태(idle/walk)에 따라 프레임을 순환 재생. 이동 슬라이드 중엔 walk, 평상시엔 idle.
    // 프레임 세트마다 크기가 달라도 화면 높이를 동일하게 맞춤(스케일 보정).
    IEnumerator PlayerAnim(SpriteRenderer sr)
    {
        int f = 0;
        bool wasWalking = false;
        while (sr != null)
        {
            Sprite[] frames = _playerWalking ? _walkFrames : _idleFrames;
            float fps = _playerWalking ? WALK_FPS : IDLE_FPS;
            if (frames == null || frames.Length == 0) { yield return null; continue; }
            if (_playerWalking != wasWalking) { f = 0; wasWalking = _playerWalking; } // 상태 전환 시 처음부터

            var spr = frames[f % frames.Length];
            sr.sprite = spr;
            sr.transform.localScale = Vector3.one * SpriteScale(spr); // 캐릭터 높이 기준 정규화
            f++;
            yield return new WaitForSeconds(1f / fps);
        }
    }

    // 프레임의 "불투명 캐릭터 높이"가 항상 PLAYER_SPRITE_H 가 되도록 하는 표시 배율.
    //  텍스처 전체 높이가 아니라 실제 캐릭터가 차지하는 픽셀 높이로 정규화 → idle/walk 여백이 달라도 같은 크기.
    float SpriteScale(Sprite spr)
    {
        if (spr == null) return 1f;
        if (_spriteScale.TryGetValue(spr, out float cached)) return cached;

        int hpx = OpaqueHeightPx(spr.texture);
        if (hpx <= 0) hpx = Mathf.Max(1, Mathf.RoundToInt(spr.bounds.size.y * PPU)); // 못 읽으면 전체 높이로
        float scale = PLAYER_SPRITE_H * HEX_R_PX / hpx; // HexSize*PPU == HEX_R_PX
        _spriteScale[spr] = scale;
        return scale;
    }

    // 텍스처에서 알파가 있는(불투명) 픽셀이 차지하는 세로 픽셀 수. 읽기 불가/빈 텍스처면 0.
    int OpaqueHeightPx(Texture2D tex)
    {
        if (tex == null) return 0;
        Color32[] px;
        try { px = tex.GetPixels32(); } catch { return 0; } // 읽기 불가 텍스처 방어
        int w = tex.width, h = tex.height;
        int minY = h, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                if (px[row + x].a > 10) { if (y < minY) minY = y; if (y > maxY) maxY = y; break; }
            }
        }
        return (maxY >= minY) ? (maxY - minY + 1) : 0;
    }

    void SetupCamera()
    {
        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        for (int r = GRID_R_MIN; r <= GRID_R_MAX; r++)
        for (int q = GRID_Q_MIN; q <= GRID_Q_MAX; q++)
        {
            Vector2 p = new Hex(q, r).ToPixel(HexSize);
            minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
            minY = Mathf.Min(minY, p.y); maxY = Mathf.Max(maxY, p.y);
        }
        float margin = HexSize * 1.2f;
        float cx = (minX + maxX) * 0.5f, cy = (minY + maxY) * 0.5f;
        float halfW = (maxX - minX) * 0.5f + margin;
        float halfH = (maxY - minY) * 0.5f + margin;

        var cam = Camera.main;
        if (cam == null)
        {
            var camGo = new GameObject("Main Camera");
            camGo.tag = "MainCamera";
            cam = camGo.AddComponent<Camera>();
        }
        cam.orthographic = true;
        cam.transform.position = new Vector3(cx, cy, -10f);
        float aspect = (Screen.height > 0) ? (float)Screen.width / Screen.height : 16f / 9f;
        cam.orthographicSize = Mathf.Max(halfH, halfW / aspect);
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.10f, 0.10f, 0.13f);

        TryAddPixelPerfect(cam, Mathf.CeilToInt(halfW * 2f * PPU), Mathf.CeilToInt(halfH * 2f * PPU));
    }

    void TryAddPixelPerfect(Camera cam, int refX, int refY)
    {
        Type t = FindType("PixelPerfectCamera");
        if (t == null)
        {
            Debug.Log("  (Pixel Perfect 패키지 없음 → Point 필터 + 직교 카메라로만 표시)");
            return;
        }
        var ppc = cam.gameObject.GetComponent(t) ?? cam.gameObject.AddComponent(t);
        SetMember(ppc, "assetsPPU", PPU);
        SetMember(ppc, "refResolutionX", Mathf.Max(64, refX));
        SetMember(ppc, "refResolutionY", Mathf.Max(64, refY));
        SetMember(ppc, "upscaleRT", false);
        SetMember(ppc, "pixelSnapping", true);
        Debug.Log($"  Pixel Perfect 적용: PPU={PPU}, refRes={Mathf.Max(64, refX)}x{Mathf.Max(64, refY)}");
    }

    static void SetMember(object o, string name, object val)
    {
        var ty = o.GetType();
        var p = ty.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (p != null && p.CanWrite) { p.SetValue(o, Convert.ChangeType(val, p.PropertyType)); return; }
        var f = ty.GetField(name, BindingFlags.Public | BindingFlags.Instance);
        if (f != null) f.SetValue(o, Convert.ChangeType(val, f.FieldType));
    }

    static Type FindType(string simpleName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); } catch { continue; }
            foreach (var tt in types) if (tt.Name == simpleName) return tt;
        }
        return null;
    }

    // ================= 상단 HP / 상태이상 표시 =================

    void BuildHpUI()
    {
        hpPlayerText = MakeHud(new Vector2(0f, 1f), new Vector2(20f, -16f),
                               TextAnchor.UpperLeft,  new Color(0.55f, 0.8f, 1f));   // 왼쪽 위
        hpEnemyText  = MakeHud(new Vector2(1f, 1f), new Vector2(-20f, -16f),
                               TextAnchor.UpperRight, new Color(1f, 0.55f, 0.55f));  // 오른쪽 위
    }

    Text MakeHud(Vector2 corner, Vector2 pos, TextAnchor anchor, Color col)
    {
        var go = new GameObject("HUD");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(popupRoot, false);
        rt.anchorMin = rt.anchorMax = rt.pivot = corner; // 화면 모서리 기준(스크린 픽셀)
        rt.anchoredPosition = pos;
        rt.sizeDelta = new Vector2(460f, 120f);
        var t = go.AddComponent<Text>();
        t.font = koFont;
        t.fontSize = 30;
        t.fontStyle = FontStyle.Bold;
        t.alignment = anchor;
        t.color = col;
        t.supportRichText = true; // (-N)/(독) 흰색 깜빡임용 컬러 태그
        t.horizontalOverflow = HorizontalWrapMode.Overflow;
        t.verticalOverflow = VerticalWrapMode.Overflow;
        return t;
    }

    void RefreshHp()
    {
        if (hpPlayerText == null) return;
        hpPlayerText.text = HpLine(player);
        hpEnemyText.text  = HpLine(enemy);
    }

    // 프로필: 이름 / HP / 방어막·중독 (상태이상 있는 것만 아래에).
    //  호버 미리보기 중이면 HP 옆에 (-N), 상태줄에 (둔화)/(독) 등을 흰색으로 깜빡임.
    string HpLine(Actor a)
    {
        if (a == null) return "";
        bool prev = _previewActive && a == _previewTarget;
        string blinkHex = WhiteBlinkHex(); // FFFFFFAA

        string s = $"{a.name}\nHP {Mathf.Max(0, a.hp)}";
        if (prev && _previewDealt > 0)
            s += $" <color=#{blinkHex}>(-{_previewDealt})</color>";

        var status = new List<string>();
        if (a.block  > 0) status.Add($"방어막 {a.block}");
        if (a.poison > 0) status.Add($"중독 {a.poison}");
        if (status.Count > 0) s += "\n" + string.Join("   ", status);

        if (prev && _previewBlock > 0)
            s += (status.Count > 0 ? "   " : "\n") + $"<color=#{blinkHex}>(방어 +{_previewBlock})</color>";

        if (prev && !string.IsNullOrEmpty(_previewStatusTag))
            s += (status.Count > 0 ? "   " : "\n") + $"<color=#{blinkHex}>{_previewStatusTag}</color>";

        return s;
    }

    Actor CellOwner(Upcoming u) => u.isPlayer ? player : enemy;

    // 슬로우 미리보기 영향 칸의 "(+N)" 부분을 흰색으로 깜빡임.
    void UpdateDeltaLabels()
    {
        if (_deltaLabels.Count == 0) return;
        string hex = WhiteBlinkHex();
        foreach (var d in _deltaLabels)
            if (d.txt != null) d.txt.text = $"{d.head} <color=#{hex}>(+{d.delta})</color>";
    }

    // 흰색 + 사인파 알파 → 리치텍스트 컬러 태그용 헥스.
    static string WhiteBlinkHex()
    {
        int aa = Mathf.RoundToInt(Mathf.Lerp(70f, 255f, Mathf.Sin(Time.time * 7f) * 0.5f + 0.5f));
        return $"FFFFFF{aa:X2}";
    }

    // 공격 조준 중 대상 호버 결과 미리보기. hovered==null 이면 끔.
    void UpdateAttackOutcomePreview(Actor attacker, Actor target, Card card, Hex? hovered)
    {
        bool over = hovered.HasValue && Hex.Distance(attacker.pos, hovered.Value) <= card.range;
        if (over) EnableOutcomePreview(attacker, target, card);
        else DisableOutcomePreview(animate: true); // 호버 떼면 슬라이드로 원복
    }

    void EnableOutcomePreview(Actor attacker, Actor target, Card card)
    {
        // HP 델타: 방어막이 먼저 흡수한 뒤 실제 깎이는 양.
        _previewTarget = target;
        _previewDealt = Mathf.Max(0, card.damage - target.block);

        // 상태 미리보기 라벨
        if (card.isSlow)            _previewStatusTag = $"(둔화 +{card.slowAmount:0})";
        else if (card.applyPoison > 0) _previewStatusTag = $"(독 +{card.applyPoison})";
        else                        _previewStatusTag = null;
        _previewActive = true;

        // 슬로우면 타임라인이 어떻게 바뀌는지 가정해서 슬라이드로 보여줌.
        if (card.isSlow && !_slowPreviewShown)
        {
            var before = ForecastActions(TL_COUNT);          // 적용 전(현재)
            _fcPreviewActor = target;
            _fcPreviewOffset = card.slowAmount;              // 대상 다음 차례를 가정해서 뒤로 밂
            _slowPreviewShown = true;
            var after = ForecastActions(TL_COUNT);           // 적용 후(가정)
            StopPreviewAnim();
            _previewAnim = StartCoroutine(AnimateTimelineShift(before, after, 0.45f));
        }
    }

    // 매 프레임: 나 우클릭 모드면 커서를 따라, 적 고정이면 적으로 ">>>" 표시.
    void UpdateAimArrow()
    {
        if (player == null) return;
        if (_aimSourceMode || _outcomeLatched)
        {
            Vector3 a = ActorTr(player).position;
            Vector3 b = _outcomeLatched && enemy != null ? ActorTr(enemy).position : MouseWorld();
            PositionAimArrow(a, b);
            PulseAimArrow();
        }
        else HideAimArrow();
    }

    Vector3 MouseWorld()
    {
        if (!GetMouseScreenPos(out Vector2 sp)) return ActorTr(player).position;
        Vector3 w = Camera.main.ScreenToWorldPoint(new Vector3(sp.x, sp.y, 10f));
        w.z = -0.9f;
        return w;
    }

    // 셰브런 풀(고정 개수)을 a→b 선 위에 분배 + 진행 방향으로 회전. (재생성 없이 위치만 갱신)
    void PositionAimArrow(Vector3 a, Vector3 b)
    {
        EnsureAimArrow();
        Vector3 dir = b - a;
        float dist = dir.magnitude;
        if (dist < 0.0001f) { foreach (var c in _chevrons) c.gameObject.SetActive(false); return; }
        dir /= dist;
        float ang = Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg - 90f; // 삼각(▲,+y) → 진행 방향
        int n = _chevrons.Count;
        for (int i = 0; i < n; i++)
        {
            float t = Mathf.Lerp(0.22f, 0.95f, n <= 1 ? 0.5f : i / (float)(n - 1));
            var c = _chevrons[i];
            c.gameObject.SetActive(true);
            Vector3 p = Vector3.Lerp(a, b, t); p.z = -0.9f;
            c.position = p;
            c.rotation = Quaternion.Euler(0f, 0f, ang);
        }
    }

    void EnsureAimArrow()
    {
        if (_aimArrow != null) return;
        _aimArrow = new GameObject("AimArrow");
        _chevrons.Clear();
        for (int i = 0; i < 6; i++)
        {
            var go = new GameObject("chev");
            go.transform.SetParent(_aimArrow.transform);
            go.transform.localScale = Vector3.one * 0.42f;
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = atkIcon;
            sr.color = new Color(1f, 0.9f, 0.3f, 0.9f);
            sr.sortingOrder = 9; // 경고(8) 위, 액터(10) 아래
            _chevrons.Add(go.transform);
        }
    }

    void HideAimArrow()
    {
        if (_aimArrow != null) { Destroy(_aimArrow); _aimArrow = null; _chevrons.Clear(); }
    }

    void PulseAimArrow()
    {
        if (_aimArrow == null) return;
        float aa = 0.4f + 0.6f * (Mathf.Sin(Time.time * 8f) * 0.5f + 0.5f);
        foreach (var c in _chevrons)
        {
            var sr = c.GetComponent<SpriteRenderer>();
            if (sr != null && sr.gameObject.activeSelf) { var col = sr.color; col.a = aa; sr.color = col; }
        }
    }

    // animate=true: 호버 해제 시 슬라이드로 원복 / false: 클릭 커밋 시 스냅(직후 실제 슬로우 연출이 이어짐).
    void DisableOutcomePreview(bool animate = false)
    {
        _previewActive = false;
        _previewTarget = null;
        _previewDealt = 0;
        _previewStatusTag = null;

        if (_slowPreviewShown) // 타임라인 미리보기 원복
        {
            var before = ForecastActions(TL_COUNT);   // 오프셋 적용된 슬로우 배치
            _slowPreviewShown = false;
            _fcPreviewActor = null;
            _fcPreviewOffset = 0f;
            var after = ForecastActions(TL_COUNT);     // 현재(원래) 배치
            StopPreviewAnim();
            if (animate) _previewAnim = StartCoroutine(AnimateTimelineShift(before, after, 0.4f));
            else RefreshTimeline();
        }
    }

    // ================= 위협 텔레그래프(데미지 경고) =================

    // 현재 적 1 (다중 적 대비해 컬렉션으로 노출).
    IEnumerable<Actor> Enemies()
    {
        if (enemy != null && !enemy.IsDead) yield return enemy;
    }

    // tile 이 적의 '다음 카드'에 당하는 자리인가? (적이 안 움직이므로 적 현재 위치 기준 사거리가 곧 위험 칸.)
    //  위협으로 보는 카드: ① 공격(Attack) ② 사거리 안 적에게 거는 디버프 상태(독 등, !targetsAlly).
    bool IsThreatened(Hex tile, out List<Actor> threats)
    {
        threats = new List<Actor>();
        foreach (var e in Enemies())
        {
            var c = e.CurrentCard; // deck[deckIndex] — 바로 다음에 발동할 카드
            if (c == null) continue;
            bool harmful = c.kind == CardKind.Attack
                        || (c.kind == CardKind.State && !c.targetsAlly); // 적 대상 디버프(독)
            if (harmful && Hex.Distance(e.pos, tile) <= c.range)
                threats.Add(e);
        }
        return threats.Count > 0;
    }

    // 지속 경고: 플레이어가 지금 자리에 그대로 있을 때 맞는 위치면 마커 + 위협 적 펄스.
    void UpdateThreatWarning()
    {
        if (warningSprite == null || player == null) return;

        // 직전 프레임에 흔들던 적 알파 복원
        foreach (var a in _pulsedThreats) SetActorAlpha(a, 1f);
        _pulsedThreats.Clear();

        if (!player.IsDead && IsThreatened(player.pos, out var threats))
        {
            if (_threatMarker == null) _threatMarker = MakeWarningMarker(player.pos);
            else _threatMarker.transform.position = PixelOf(player.pos, -0.7f);
            PulseWarning(_threatMarker);

            float ea = 0.4f + 0.6f * (Mathf.Sin(Time.time * 6f) * 0.5f + 0.5f);
            foreach (var e in threats) { SetActorAlpha(e, ea); _pulsedThreats.Add(e); }
        }
        else if (_threatMarker != null)
        {
            Destroy(_threatMarker); _threatMarker = null;
        }
    }

    void SetActorAlpha(Actor a, float alpha)
    {
        var tr = ActorTr(a);
        if (tr == null) return;
        var sr = tr.GetComponent<SpriteRenderer>();
        if (sr == null) return;
        var c = sr.color; c.a = alpha; sr.color = c;
    }

    GameObject MakeWarningMarker(Hex h)
    {
        var go = new GameObject("ThreatWarning");
        go.transform.position = PixelOf(h, -0.7f);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = warningSprite;
        sr.sortingOrder = 8; // 채움 하이라이트(4~6) 위, 액터(10) 아래
        sr.color = new Color(1f, 0.25f, 0.15f, 1f); // 빨강/주황
        return go;
    }

    void PulseWarning(GameObject marker)
    {
        if (marker == null) return;
        var sr = marker.GetComponent<SpriteRenderer>();
        if (sr == null) return;
        float a = 0.45f + 0.55f * (Mathf.Sin(Time.time * 6f) * 0.5f + 0.5f);
        var c = sr.color; c.a = a; sr.color = c;
    }

    // ================= 코드로 도형 스프라이트 =================

    // 위협 경고 마커: 굵은 육각 테두리 + 가운데 "!" (흰색 → 런타임에 빨강 틴트). 채움형 하이라이트와 구분.
    Sprite MakeWarningSprite(int R, int ppu)
    {
        int w = Mathf.CeilToInt(Mathf.Sqrt(3f) * R);
        int h = 2 * R;
        var tex = NewTex(w, h);
        var px = new Color32[w * h];
        Vector2 c = new Vector2(w / 2f, h / 2f);
        var outer = HexVerts(c, R * 0.96f);
        var inner = HexVerts(c, R * 0.72f); // 안쪽을 비워 테두리만 남김

        // "!" 기하: 가운데 세로 막대 + 아래 점
        float bw = R * 0.10f;
        float barTop = c.y + R * 0.42f, barBot = c.y - R * 0.02f;
        Vector2 dotC = new Vector2(c.x, c.y - R * 0.28f);
        float dotR = R * 0.13f;

        var white = new Color32(255, 255, 255, 255);
        var clear = new Color32(0, 0, 0, 0);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
            bool ring = InsideConvex(p, outer) && !InsideConvex(p, inner);
            bool bar  = Mathf.Abs(p.x - c.x) <= bw && p.y <= barTop && p.y >= barBot;
            bool dot  = (p - dotC).sqrMagnitude <= dotR * dotR;
            px[y * w + x] = (ring || bar || dot) ? white : clear;
        }
        tex.SetPixels32(px);
        tex.Apply();
        return Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), ppu);
    }

    // pointy-top 육각형 꼭짓점 (중심 c, 반지름 r).
    static Vector2[] HexVerts(Vector2 c, float r)
    {
        var v = new Vector2[6];
        for (int i = 0; i < 6; i++)
        {
            float ang = Mathf.Deg2Rad * (60 * i + 90);
            v[i] = c + new Vector2(Mathf.Cos(ang) * r, Mathf.Sin(ang) * r);
        }
        return v;
    }

    Sprite MakeHexSprite(int R, int ppu, float inset)
    {
        int w = Mathf.CeilToInt(Mathf.Sqrt(3f) * R);
        int h = 2 * R;
        var tex = NewTex(w, h);
        var px = new Color32[w * h];
        Vector2 c = new Vector2(w / 2f, h / 2f);
        var verts = new Vector2[6];
        float rr = R * inset;
        for (int i = 0; i < 6; i++)
        {
            float ang = Mathf.Deg2Rad * (60 * i + 90);
            verts[i] = c + new Vector2(Mathf.Cos(ang) * rr, Mathf.Sin(ang) * rr);
        }
        var white = new Color32(255, 255, 255, 255);
        var clear = new Color32(0, 0, 0, 0);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            px[y * w + x] = InsideConvex(new Vector2(x + 0.5f, y + 0.5f), verts) ? white : clear;
        tex.SetPixels32(px);
        tex.Apply();
        return Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), ppu);
    }

    Sprite MakeDiscSprite(int r, int ppu)
    {
        int s = 2 * r;
        var tex = NewTex(s, s);
        var px = new Color32[s * s];
        Vector2 c = new Vector2(s / 2f, s / 2f);
        var white = new Color32(255, 255, 255, 255);
        var black = new Color32(0, 0, 0, 255);
        var clear = new Color32(0, 0, 0, 0);
        float outline = 2f;
        for (int y = 0; y < s; y++)
        for (int x = 0; x < s; x++)
        {
            float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c);
            if (d <= r - outline)      px[y * s + x] = white;
            else if (d <= r)           px[y * s + x] = black;
            else                       px[y * s + x] = clear;
        }
        tex.SetPixels32(px);
        tex.Apply();
        return Sprite.Create(tex, new Rect(0, 0, s, s), new Vector2(0.5f, 0.5f), ppu);
    }

    static Texture2D NewTex(int w, int h)
    {
        return new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
    }

    static bool InsideConvex(Vector2 p, Vector2[] v)
    {
        bool neg = false, pos = false;
        for (int i = 0; i < v.Length; i++)
        {
            Vector2 a = v[i], b = v[(i + 1) % v.Length];
            float cross = (b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x);
            if (cross < 0) neg = true; else if (cross > 0) pos = true;
            if (neg && pos) return false;
        }
        return true;
    }

    // ================= 하단 타임라인 UI =================

    void BuildTimelineUI()
    {
        var canvasGo = new GameObject("TimelineCanvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        var scaler = canvasGo.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 0.5f;
        canvasGo.AddComponent<GraphicRaycaster>();

        var rowGo = new GameObject("TimelineRow");
        tlRow = rowGo.AddComponent<RectTransform>();
        tlRow.SetParent(canvasGo.transform, false);
        tlRow.anchorMin = tlRow.anchorMax = new Vector2(0.5f, 0f);
        tlRow.pivot = new Vector2(0.5f, 0f);
        tlRow.anchoredPosition = new Vector2(0f, TL_BOTTOM);
        tlRow.sizeDelta = new Vector2(TL_COUNT * (TL_CELL + TL_GAP), TL_CELL + 40f);

        if (uiFont == null) uiFont = LoadBuiltinFont();
        if (koFont == null) koFont = LoadKoreanFont() ?? uiFont; // 한글 폰트 (실패 시 ASCII 폰트)
        if (atkIcon == null) atkIcon = MakeTriangleSprite(64, PPU); // 공격
        if (movIcon == null) movIcon = MakeDiamondSprite(64, PPU);  // 이동
        if (stIcon  == null) stIcon  = discSprite;                  // 상태 (원)

        BuildTooltip();
        RefreshTimeline();
    }

    // 스케줄러 상태를 복제해 앞으로의 행동 N개를 시각순으로 예측.
    // (실제 nextTime/deckIndex 는 건드리지 않음. 슬로우 같은 미래 개입은 모델링하지
    //  않으므로 뒤로 갈수록 잠정 — 실제로 슬로우가 걸리면 다음 RefreshTimeline 에서 반영됨.)
    List<Upcoming> ForecastActions(int count)
    {
        float pT = player.nextTime; int pIdx = player.deckIndex;
        float eT = enemy.nextTime;  int eIdx = enemy.deckIndex;
        // 슬로우 호버 미리보기: 대상의 다음 차례를 가정해서 뒤로 민 채로 예측.
        if (_fcPreviewActor == player) pT += _fcPreviewOffset;
        else if (_fcPreviewActor == enemy) eT += _fcPreviewOffset;
        var list = new List<Upcoming>(count);
        for (int i = 0; i < count; i++)
        {
            if (pT <= eT) // 동점은 플레이어 우선 (스케줄러 선택 규칙과 동일)
            {
                var c = player.deck[pIdx];
                list.Add(new Upcoming { isPlayer = true, time = pT, cardName = c.name, kind = c.kind, card = c });
                pT += c.Delay; pIdx = (pIdx + 1) % player.deck.Count;
            }
            else
            {
                var c = enemy.deck[eIdx];
                list.Add(new Upcoming { isPlayer = false, time = eT, cardName = c.name, kind = c.kind, card = c });
                eT += c.Delay; eIdx = (eIdx + 1) % enemy.deck.Count;
            }
        }
        return list;
    }

    void RefreshTimeline()
    {
        if (tlRow == null) return;
        foreach (var g in tlItems) Destroy(g);
        tlItems.Clear();
        tlCellRects.Clear();
        tlCellInfos.Clear();
        _deltaLabels.Clear(); // 옛 라벨 참조 제거 (셀과 함께 파괴됨)
        // 셀이 새로 그려졌으니 미리보기/다음행동 표시도 비우고 다음 Update 에서 재계산.
        ClearPreviewVisuals();
        previewIndex = -1;

        var fc = ForecastActions(TL_COUNT);
        float step = TL_CELL + TL_GAP;
        float totalW = TL_COUNT * TL_CELL + (TL_COUNT - 1) * TL_GAP;
        float startX = -totalW / 2f + TL_CELL / 2f;

        int endIdx = -1; // 시간 창을 처음 넘는 칸 (그 앞에 라운드 끝선)
        for (int i = 0; i < fc.Count; i++)
        {
            float t = (TL_COUNT <= 1) ? 0f : (float)i / (TL_COUNT - 1);
            // 앞쪽 2칸은 또렷, 뒤로 갈수록 흐리고 작게.
            float fade  = (i < 2) ? 1f : Mathf.Lerp(0.95f, 0.28f, t);
            float scale = Mathf.Lerp(1f, 0.72f, t);
            BuildTimelineCell(fc[i], startX + i * step, fade, scale);
            if (endIdx < 0 && fc[i].time > TIME_WINDOW) endIdx = i;
        }

        DrawRoundEndLine(endIdx, startX, step);
    }

    // 슬롯(0..) → 화면 x / 페이드 / 스케일 (RefreshTimeline 의 분배식과 동일).
    float SlotX(float slot, float startX, float step) => startX + slot * step;
    float SlotFade(float slot)
    {
        float t = (TL_COUNT <= 1) ? 0f : Mathf.Clamp01(slot / (TL_COUNT - 1));
        return slot < 2f ? 1f : Mathf.Lerp(0.95f, 0.28f, t);
    }
    float SlotScale(float slot)
    {
        float t = (TL_COUNT <= 1) ? 0f : Mathf.Clamp01(slot / (TL_COUNT - 1));
        return Mathf.Lerp(1f, 0.72f, t);
    }

    // 액터별 등장 순번(occ). 같은 카드 흐름은 before/after 에서 같은 (주인, occ) 로 매칭된다.
    static int[] OccIndices(List<Upcoming> list)
    {
        var occ = new int[list.Count];
        int p = 0, e = 0;
        for (int i = 0; i < list.Count; i++)
            occ[i] = list[i].isPlayer ? p++ : e++;
        return occ;
    }
    static long OccKey(bool isPlayer, int occ) => (isPlayer ? 1L : 0L) * 1000 + occ;

    // 슬로우 등으로 타임라인이 바뀔 때: ① 바뀔 카드들을 잠깐 깜빡여 예고 →
    // ② 각 카드가 이전 슬롯에서 새 슬롯으로 슬라이드(밀린 카드는 오른쪽으로/화면 밖으로).
    IEnumerator AnimateTimelineShift(List<Upcoming> before, List<Upcoming> after, float dur)
    {
        // 이전 슬라이드 임시 셀이 남아있으면 정리
        CleanAnimTemp();
        _buildingAnimTemp = true; // 슬라이드 임시 셀엔 (+N) 라벨 등록 안 함
        // 기존 셀/미리보기/툴팁 정리
        foreach (var g in tlItems) Destroy(g);
        tlItems.Clear(); tlCellRects.Clear(); tlCellInfos.Clear();
        _deltaLabels.Clear();
        ClearPreviewVisuals(); previewIndex = -1; HideTooltip();

        float step = TL_CELL + TL_GAP;
        float totalW = TL_COUNT * TL_CELL + (TL_COUNT - 1) * TL_GAP;
        float startX = -totalW / 2f + TL_CELL / 2f;
        float outSlot = TL_COUNT + 0.6f; // 화면 오른쪽 밖(밀려나는 카드 목적지)

        int[] occB = OccIndices(before), occA = OccIndices(after);
        var afterSlot = new Dictionary<long, int>();
        for (int j = 0; j < after.Count; j++) afterSlot[OccKey(after[j].isPlayer, occA[j])] = j;

        var beforeKeys = new HashSet<long>();
        // (rt, cg, fromSlot, toSlot, fadeOut, fadeIn, willMove)
        var movers = new List<(RectTransform rt, CanvasGroup cg, float from, float to, bool fadeOut, bool fadeIn, bool moves)>();

        for (int i = 0; i < before.Count; i++)
        {
            long k = OccKey(before[i].isPlayer, occB[i]);
            beforeKeys.Add(k);
            bool found = afterSlot.TryGetValue(k, out int j);
            var rt = CreateCellVisual(before[i], 1f, SlotScale(i));
            _animTemp.Add(rt.gameObject);
            var cg = rt.GetComponent<CanvasGroup>();
            float to = found ? j : outSlot;
            movers.Add((rt, cg, i, to, !found, false, !found || j != i));
        }
        for (int j = 0; j < after.Count; j++) // after 에 새로 등장한 카드(앞쪽으로 당겨진 것) → 페이드 인
        {
            long k = OccKey(after[j].isPlayer, occA[j]);
            if (beforeKeys.Contains(k)) continue;
            var rt = CreateCellVisual(after[j], 1f, SlotScale(j));
            _animTemp.Add(rt.gameObject);
            var cg = rt.GetComponent<CanvasGroup>();
            movers.Add((rt, cg, j, j, false, true, true));
        }

        // ① 예고: 현재(before) 배치에서, 움직일 카드만 깜빡임
        float pe = 0f, pre = 0.5f;
        while (pe < pre)
        {
            pe += Time.deltaTime;
            float pulse = 0.4f + 0.6f * (Mathf.Sin(Time.time * 11f) * 0.5f + 0.5f);
            foreach (var m in movers)
            {
                m.rt.anchoredPosition = new Vector2(SlotX(m.from, startX, step), 0f);
                m.rt.localScale = Vector3.one * SlotScale(m.from);
                float a = SlotFade(Mathf.Min(m.from, TL_COUNT - 1));
                m.cg.alpha = m.moves ? a * pulse : a; // 움직일 카드만 깜빡
            }
            yield return null;
        }

        // ② 슬라이드: from → to
        float e = 0f;
        while (e < dur)
        {
            e += Time.deltaTime;
            float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(e / dur));
            foreach (var m in movers)
            {
                float slot = Mathf.Lerp(m.from, m.to, k);
                m.rt.anchoredPosition = new Vector2(SlotX(slot, startX, step), 0f);
                float cs = Mathf.Clamp(slot, 0f, TL_COUNT - 1);
                m.rt.localScale = Vector3.one * SlotScale(cs);
                float a = SlotFade(cs);
                if (m.fadeOut) a *= (1f - k);
                if (m.fadeIn)  a *= k;
                m.cg.alpha = a;
            }
            yield return null;
        }

        CleanAnimTemp();
        _previewAnim = null;
        _buildingAnimTemp = false;
        RefreshTimeline(); // 최종 상태 깔끔히 재구성 (여기서 (+N) 라벨 등록됨)
    }

    void CleanAnimTemp()
    {
        foreach (var g in _animTemp) if (g) Destroy(g);
        _animTemp.Clear();
    }

    void StopPreviewAnim()
    {
        if (_previewAnim != null) { StopCoroutine(_previewAnim); _previewAnim = null; }
        CleanAnimTemp();
        _buildingAnimTemp = false;
    }

    void BuildTimelineCell(Upcoming u, float x, float fade, float scale)
    {
        var rt = CreateCellVisual(u, fade, scale);
        rt.anchoredPosition = new Vector2(x, 0f);
        tlItems.Add(rt.gameObject);
        tlCellRects.Add(rt);   // 호버 판정용
        tlCellInfos.Add(u);
    }

    // 셀 비주얼만 생성해 RectTransform 반환 (위치/등록은 호출자 담당). CanvasGroup 포함(페이드용).
    RectTransform CreateCellVisual(Upcoming u, float fade, float scale)
    {
        KindVisual(u.kind, out Sprite iconSprite, out Color kindColor, out string tag);
        // 상태 카드는 버프/디버프를 구분해 표기 (BUF=아군 버프 / DEB=적 디버프).
        if (u.kind == CardKind.State && u.card != null)
            tag = u.card.targetsAlly ? "BUF" : "DEB";

        var cell = new GameObject(u.isPlayer ? "Cell_P" : "Cell_E");
        var rt = cell.AddComponent<RectTransform>();
        rt.SetParent(tlRow, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f);
        rt.pivot = new Vector2(0.5f, 0f);
        rt.sizeDelta = new Vector2(TL_CELL, TL_CELL);
        rt.localScale = Vector3.one * scale;
        cell.AddComponent<CanvasGroup>();

        // 배경: 누구 카드인지 (플레이어=푸른 어둠 / 적=붉은 어둠)
        var bg = cell.AddComponent<Image>();
        Color bgCol = u.isPlayer ? new Color(0.14f, 0.18f, 0.28f) : new Color(0.28f, 0.15f, 0.17f);
        bgCol.a = 0.9f * fade;
        bg.color = bgCol;

        // 상단 띠: 누구 카드인지 한 번 더 (파랑/빨강)
        var strip = new GameObject("strip");
        var srt = strip.AddComponent<RectTransform>();
        srt.SetParent(rt, false);
        srt.anchorMin = new Vector2(0f, 1f); srt.anchorMax = new Vector2(1f, 1f);
        srt.pivot = new Vector2(0.5f, 1f);
        srt.sizeDelta = new Vector2(0f, 12f);
        srt.anchoredPosition = Vector2.zero;
        var stripImg = strip.AddComponent<Image>();
        Color actorCol = u.isPlayer ? new Color(0.35f, 0.65f, 1f) : new Color(1f, 0.4f, 0.4f);
        actorCol.a = fade; stripImg.color = actorCol;

        // 아이콘: 행동 종류 (모양 + 색)  공격=삼각/주황, 이동=마름모/초록, 상태=원/보라
        var iconGo = new GameObject("icon");
        var irt = iconGo.AddComponent<RectTransform>();
        irt.SetParent(rt, false);
        irt.anchorMin = irt.anchorMax = new Vector2(0.5f, 0.5f);
        irt.pivot = new Vector2(0.5f, 0.5f);
        irt.anchoredPosition = new Vector2(0f, 14f);
        irt.sizeDelta = new Vector2(TL_CELL * 0.50f, TL_CELL * 0.50f);
        var icon = iconGo.AddComponent<Image>();
        icon.sprite = iconSprite;
        kindColor.a = fade; icon.color = kindColor;

        // 하단 라벨: "<종류> t<시각>". 슬로우 미리보기 중 영향 칸이면 "t<원래> (+<딜레이>)" (+부분 흰색 깜빡).
        if (uiFont != null)
        {
            Color labelCol = kindColor; labelCol.a = fade;
            var lbl = AddText(rt, $"{tag} t{u.time:0}", new Vector2(0f, 4f), new Vector2(TL_CELL, 26f), 19, labelCol);

            bool slowedCell = !_buildingAnimTemp && _fcPreviewActor != null && CellOwner(u) == _fcPreviewActor;
            if (slowedCell)
            {
                lbl.supportRichText = true;
                int delta = Mathf.RoundToInt(_fcPreviewOffset);
                float orig = u.time - _fcPreviewOffset;     // 슬로우 적용 전 원래 시각
                _deltaLabels.Add((lbl, $"{tag} t{orig:0}", delta));
            }
        }

        return rt;
    }

    // 행동 종류별 아이콘/색/태그.
    void KindVisual(CardKind kind, out Sprite sprite, out Color color, out string tag)
    {
        switch (kind)
        {
            case CardKind.Attack:
                sprite = atkIcon; color = new Color(1f, 0.55f, 0.30f); tag = "ATK"; break; // 주황 삼각
            case CardKind.Move:
                sprite = movIcon; color = new Color(0.40f, 0.90f, 0.50f); tag = "MOV"; break; // 초록 마름모
            default: // State
                sprite = stIcon;  color = new Color(0.78f, 0.55f, 1f); tag = "BUF"; break; // 보라 원
        }
    }

    void DrawRoundEndLine(int endIdx, float startX, float step)
    {
        // endIdx 칸 바로 앞(왼쪽)에 선. 8칸 안에서 안 끝나면 맨 오른쪽 끝에 표시.
        float x = (endIdx >= 0)
            ? startX + endIdx * step - step / 2f
            : startX + (TL_COUNT - 1) * step + step / 2f;

        var line = new GameObject("RoundEndLine");
        var rt = line.AddComponent<RectTransform>();
        rt.SetParent(tlRow, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f);
        rt.pivot = new Vector2(0.5f, 0f);
        rt.anchoredPosition = new Vector2(x, -6f);
        rt.sizeDelta = new Vector2(5f, TL_CELL + 26f);
        var img = line.AddComponent<Image>();
        img.color = new Color(1f, 0.85f, 0.2f, 0.95f);
        tlItems.Add(line);

        if (uiFont != null)
            AddText(rt, "ROUND\nEND", new Vector2(0f, TL_CELL + 28f), new Vector2(90f, 40f), 16, new Color(1f, 0.85f, 0.2f, 1f));
    }

    Text AddText(RectTransform parent, string s, Vector2 anchoredPos, Vector2 size, int fontSize, Color color)
    {
        var go = new GameObject("txt");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f);
        rt.pivot = new Vector2(0.5f, 0f);
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = size;
        var txt = go.AddComponent<Text>();
        txt.font = uiFont;
        txt.alignment = TextAnchor.MiddleCenter;
        txt.fontSize = fontSize;
        txt.color = color;
        txt.horizontalOverflow = HorizontalWrapMode.Overflow;
        txt.verticalOverflow = VerticalWrapMode.Overflow;
        txt.text = s;
        return txt;
    }

    // ================= 타임라인 호버 → 카드 확대 툴팁 =================

    const int HOVER_NONE  = -1;
    const int HOVER_ENEMY = -2;

    int pinnedKey = HOVER_NONE; // 우클릭으로 고정된 대상 (칸 인덱스 / HOVER_ENEMY / HOVER_NONE)
    bool _pinned;               // 지금 표시중인 게 고정된 것인지 (툴팁에 (고정) 표기용)

    void Update()
    {
        UpdateThreatWarning(); // 지속 위협 경고 (UI 빌드와 무관하게 항상)
        RefreshHp();           // 상단 HP/방어/중독 갱신
        UpdateAimArrow();      // 커서추적/고정 >>> 표시
        UpdateDeltaLabels();   // 타임라인 "t10 (+20)" 깜빡임

        if (tooltipGo == null) return;

        // 현재 마우스가 가리키는 대상
        int hovered = HOVER_NONE;
        if (GetMouseScreenPos(out Vector2 mp))
        {
            for (int i = 0; i < tlCellRects.Count; i++)
            {
                var rt = tlCellRects[i];
                if (rt != null && RectTransformUtility.RectangleContainsScreenPoint(rt, mp, null)) { hovered = i; break; }
            }
            if (hovered == HOVER_NONE && IsHoveringEnemy(mp)) hovered = HOVER_ENEMY;
        }

        // 우클릭: 인텐트 고정 토글 (단, 공격 조준 중엔 우클릭=결과 미리보기 래치이므로 제외)
        if (!_aiming && RightClickPressed())
        {
            if (hovered == HOVER_NONE) pinnedKey = HOVER_NONE;        // 빈 곳 우클릭 → 해제
            else if (hovered == pinnedKey) pinnedKey = HOVER_NONE;     // 같은 것 다시 → 해제
            else pinnedKey = hovered;                                  // 다른 것 → 그것으로 고정
        }

        // 고정된 게 있으면 그걸, 없으면 현재 호버를 표시
        int show = (pinnedKey != HOVER_NONE) ? pinnedKey : hovered;
        _pinned = (pinnedKey != HOVER_NONE);
        RenderHoverUI(show);
        AnimatePreview();
    }

    void RenderHoverUI(int key)
    {
        if (key == HOVER_ENEMY)
        {
            if (enemy == null || enemy.IsDead) { HideTooltip(); SetPreview(HOVER_NONE, null, 0, 0f); return; }
            var info = EnemyHoverInfo();
            Vector2 sp = (Vector2)Camera.main.WorldToScreenPoint(ActorTr(enemy).position + Vector3.up * (HexSize * 0.9f));
            ShowTooltip(info, sp);
            SetPreview(HOVER_ENEMY, info, -1, enemy.nextTime); // afterIndex=-1 → 첫 적 칸 깜빡임
        }
        else if (key >= 0 && key < tlCellRects.Count && tlCellRects[key] != null)
        {
            var u = tlCellInfos[key];
            ShowTooltip(u, CellTopScreen(tlCellRects[key]));
            float nextT = u.time + (u.card != null ? u.card.Delay : 0f);
            SetPreview(key, u, key, nextT);
        }
        else
        {
            HideTooltip();
            SetPreview(HOVER_NONE, null, 0, 0f);
        }
    }

    bool RightClickPressed()
    {
        var m = Mouse.current;
        if (m != null) return m.rightButton.wasPressedThisFrame;
        try { return Input.GetMouseButtonDown(1); } catch { return false; }
    }

    // 마우스가 맵 위 적 토큰(적이 점유한 헥사) 위에 있는지.
    bool IsHoveringEnemy(Vector2 screenMouse)
    {
        if (enemy == null || enemy.IsDead) return false;
        Vector3 w = Camera.main.ScreenToWorldPoint(new Vector3(screenMouse.x, screenMouse.y, 10f));
        return Hex.FromPixel(new Vector2(w.x, w.y), HexSize) == enemy.pos;
    }

    // 적의 "다음 행동" = 적의 현재 카드(다음 차례에 발동)를 Upcoming 으로.
    Upcoming EnemyHoverInfo()
    {
        var c = enemy.CurrentCard;
        return new Upcoming { isPlayer = false, time = enemy.nextTime, cardName = c.name, kind = c.kind, card = c };
    }

    // 오버레이 캔버스 RectTransform 의 위쪽 중앙 화면 픽셀 좌표.
    static Vector2 CellTopScreen(RectTransform rt)
    {
        var c = new Vector3[4];
        rt.GetWorldCorners(c); // 오버레이 캔버스 → 코너가 스크린 픽셀
        return new Vector2((c[1].x + c[2].x) * 0.5f, c[1].y);
    }

    // 호버한 칸: ① 공격이면 사거리 범위 깜빡임 ② 그 주인의 "다음 행동" 위치 표시.
    // key: 호버 대상 식별자 (타임라인 칸 인덱스 0.., 또는 HOVER_ENEMY/HOVER_NONE).
    // afterIndex: "다음 행동" 검색 시작 인덱스 (칸 호버=그 칸 i, 적 토큰 호버=-1 → 첫 적 칸).
    // nextT: 라벨에 쓸 다음 행동 시각.
    void SetPreview(int key, Upcoming? info, int afterIndex, float nextT)
    {
        if (key == previewIndex) return; // 같은 대상 계속 호버 → 재생성 안 함
        ClearPreviewVisuals();
        previewIndex = key;

        if (key == HOVER_NONE || info == null) return;
        Upcoming u = info.Value;

        // ① 다음 행동의 범위 표시: 공격=사거리, 이동=이동 범위, 상태=시전 사거리.
        if (u.card != null)
        {
            Actor owner = u.isPlayer ? player : enemy;
            Actor opp   = u.isPlayer ? enemy : player;

            if (u.card.kind == CardKind.Attack)
            {
                previewColor = u.isPlayer ? new Color(0.45f, 0.7f, 1f) : new Color(1f, 0.5f, 0.45f);
                foreach (var h in HexesWithinRange(owner.pos, u.card.range))
                {
                    if (h == owner.pos) continue; // 자기 타일 제외
                    AddPreviewTile(h);
                }
            }
            else if (u.card.kind == CardKind.Move)
            {
                previewColor = new Color(0.40f, 0.90f, 0.50f); // 이동=초록
                foreach (var h in ReachableHexes(owner.pos, u.card.moveRange, opp.pos))
                    AddPreviewTile(h);
            }
            else if (u.card.kind == CardKind.State && !u.card.targetsAlly)
            {
                // 적 대상 디버프(독 등) 시전 사거리. 버프(아군 대상)는 자기에게만이라 표시 안 함.
                previewColor = new Color(0.78f, 0.55f, 1f); // 독=보라
                foreach (var h in HexesWithinRange(owner.pos, u.card.range))
                {
                    if (h == owner.pos) continue; // 자기 타일 제외
                    AddPreviewTile(h);
                }
            }
        }

        // ② 다음 행동 표시
        BuildNextActionIndicator(afterIndex, u.isPlayer, nextT);
    }

    void AddPreviewTile(Hex h)
    {
        var go = new GameObject("RangePreview");
        go.transform.position = PixelOf(h, -0.4f);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = hexSprite;
        sr.sortingOrder = 4;
        sr.color = previewColor;
        previewHL.Add(sr);
    }

    // 지금 마우스를 올린 칸(hoverIndex)을 글로우로 깜빡이고,
    // 그 주인이 "그 다음에" 행동하는 시점은 글로우 없이 "다음 t…" 라벨만 깜빡인다.
    //  hoverIndex: 호버한 타임라인 칸 인덱스 (적 토큰 호버=-1 → 첫 적 칸을 대신 깜빡임).
    void BuildNextActionIndicator(int hoverIndex, bool ownerIsPlayer, float nextT)
    {
        int nextCell = -1;
        for (int j = hoverIndex + 1; j < tlCellInfos.Count; j++)
            if (tlCellInfos[j].isPlayer == ownerIsPlayer) { nextCell = j; break; }

        Color col = ownerIsPlayer ? new Color(0.5f, 0.8f, 1f) : new Color(1f, 0.55f, 0.5f);

        nextMarkerGo = new GameObject("NextActionMarker");
        var root = nextMarkerGo.AddComponent<RectTransform>();
        root.SetParent(tlRow, false);
        root.anchorMin = root.anchorMax = new Vector2(0.5f, 0f);
        root.pivot = new Vector2(0.5f, 0f);
        root.anchoredPosition = Vector2.zero;
        root.sizeDelta = Vector2.zero;
        nextMarkerCg = nextMarkerGo.AddComponent<CanvasGroup>();
        nextMarkerGo.transform.SetAsLastSibling();

        // ① 지금 호버 중인 칸을 글로우로 깜빡임. (적 토큰 호버는 호버 칸이 없으니 첫 적 칸을 대신 사용)
        int glowCell = (hoverIndex >= 0) ? hoverIndex : nextCell;
        if (glowCell >= 0 && glowCell < tlCellRects.Count && tlCellRects[glowCell] != null)
        {
            var cellRt = tlCellRects[glowCell];
            var g = new GameObject("glow");
            var grt = g.AddComponent<RectTransform>();
            grt.SetParent(root, false);
            grt.anchorMin = grt.anchorMax = new Vector2(0.5f, 0f);
            grt.pivot = new Vector2(0.5f, 0f);
            grt.anchoredPosition = new Vector2(cellRt.anchoredPosition.x, 0f);
            grt.sizeDelta = new Vector2(TL_CELL + 12f, TL_CELL + 12f);
            grt.localScale = cellRt.localScale;
            g.AddComponent<Image>().color = new Color(col.r, col.g, col.b, 0.5f);
        }

        // ② 다음 행동 시점은 글로우 없이 "다음 t…" 라벨만 (깜빡임).
        if (nextCell >= 0)
        {
            // 보이는 8칸 안 → 그 칸 위에 라벨만
            var cellRt = tlCellRects[nextCell];
            MarkerText($"▼ 다음 t{nextT:0}", new Vector2(cellRt.anchoredPosition.x, TL_CELL + 14f), 18, col);
        }
        else
        {
            // 8칸 밖 → 라운드 끝선(맨 오른쪽) 옆에 "다음 행동 t…" 라벨
            float step = TL_CELL + TL_GAP;
            float totalW = TL_COUNT * TL_CELL + (TL_COUNT - 1) * TL_GAP;
            float startX = -totalW / 2f + TL_CELL / 2f;
            float rightEnd = startX + (TL_COUNT - 1) * step + TL_CELL / 2f;

            var box = new GameObject("box");
            var brt = box.AddComponent<RectTransform>();
            brt.SetParent(root, false);
            brt.anchorMin = brt.anchorMax = new Vector2(0.5f, 0f);
            brt.pivot = new Vector2(0f, 0f);
            brt.anchoredPosition = new Vector2(rightEnd + 22f, 0f);
            brt.sizeDelta = new Vector2(150f, TL_CELL);
            box.AddComponent<Image>().color = new Color(col.r, col.g, col.b, 0.28f);

            MarkerText($"▶ 다음 행동\nt{nextT:0}", new Vector2(rightEnd + 22f + 75f, TL_CELL / 2f), 20, col);
        }
    }

    void MarkerText(string s, Vector2 pos, int size, Color color)
    {
        var go = new GameObject("mtxt");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(nextMarkerGo.transform, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = pos;
        rt.sizeDelta = new Vector2(170f, 56f);
        var t = go.AddComponent<Text>();
        t.font = koFont; t.fontSize = size; t.fontStyle = FontStyle.Bold;
        t.alignment = TextAnchor.MiddleCenter; t.color = color;
        t.horizontalOverflow = HorizontalWrapMode.Overflow;
        t.verticalOverflow = VerticalWrapMode.Overflow;
        t.text = s;
    }

    void ClearPreviewVisuals()
    {
        foreach (var sr in previewHL) if (sr) Destroy(sr.gameObject);
        previewHL.Clear();
        if (nextMarkerGo != null) { Destroy(nextMarkerGo); nextMarkerGo = null; nextMarkerCg = null; }
    }

    void AnimatePreview()
    {
        float s = Mathf.Sin(Time.time * 7f) * 0.5f + 0.5f;
        if (previewHL.Count > 0)
        {
            Color c = previewColor; c.a = Mathf.Lerp(0.12f, 0.55f, s);
            foreach (var sr in previewHL) if (sr) sr.color = c;
        }
        if (nextMarkerCg != null) nextMarkerCg.alpha = Mathf.Lerp(0.3f, 1f, s);
    }

    void BuildTooltip()
    {
        var go = new GameObject("CardTooltip");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(popupRoot, false); // 스크린픽셀 캔버스 → 화면 어디에든 배치 가능
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 0f); // 좌하단 기준 → anchoredPosition = 스크린 픽셀
        rt.pivot = new Vector2(0.5f, 0f);
        rt.sizeDelta = new Vector2(300f, 230f);

        var bg = go.AddComponent<Image>();
        bg.color = new Color(0.05f, 0.06f, 0.09f, 0.97f);

        var border = new GameObject("border");
        var brt = border.AddComponent<RectTransform>();
        brt.SetParent(rt, false);
        brt.anchorMin = new Vector2(0f, 1f); brt.anchorMax = new Vector2(1f, 1f); brt.pivot = new Vector2(0.5f, 1f);
        brt.sizeDelta = new Vector2(0f, 6f); brt.anchoredPosition = Vector2.zero;
        border.AddComponent<Image>().color = new Color(1f, 0.9f, 0.4f, 0.9f);

        tooltipTitle = MakeTooltipText(rt, koFont, 24, FontStyle.Bold, new Vector2(0f, -12f), new Vector2(280f, 72f), TextAnchor.UpperCenter);
        tooltipBody  = MakeTooltipText(rt, koFont, 19, FontStyle.Normal, new Vector2(0f, -82f), new Vector2(272f, 140f), TextAnchor.UpperLeft);

        tooltipGo = go;
        go.SetActive(false);
    }

    Text MakeTooltipText(RectTransform parent, Font font, int size, FontStyle style, Vector2 pos, Vector2 sz, TextAnchor anchor)
    {
        var go = new GameObject("txt");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = pos;
        rt.sizeDelta = sz;
        var t = go.AddComponent<Text>();
        t.font = font; t.fontSize = size; t.fontStyle = style; t.alignment = anchor;
        t.color = Color.white;
        t.horizontalOverflow = HorizontalWrapMode.Wrap;
        t.verticalOverflow = VerticalWrapMode.Overflow;
        return t;
    }

    // screenPos: 툴팁이 그 위로 떠오를 화면 기준점(픽셀).
    void ShowTooltip(Upcoming u, Vector2 screenPos)
    {
        var c = u.card;
        if (c == null) { HideTooltip(); return; }

        string who = u.isPlayer ? "내 카드" : "적 행동";
        string pin = _pinned ? "  (고정 · 우클릭 해제)" : "";
        tooltipTitle.text = $"{c.name}\n[{KindKorean(c.kind)}] · {who}{pin}";
        tooltipTitle.color = u.isPlayer ? new Color(0.6f, 0.8f, 1f) : new Color(1f, 0.6f, 0.6f);

        string body = $"딜레이 {c.Delay:0.0} (작을수록 빠름)\n";
        if (c.kind == CardKind.Attack)
        {
            body += $"사거리 {c.range}칸,  데미지 {c.damage}";
            if (c.isSlow) body += $"\n슬로우: 명중 시 상대 차례 +{c.slowAmount:0}";
        }
        else if (c.kind == CardKind.Move)
        {
            body += $"이동: 최대 {c.moveRange}칸 (클릭으로 목적지 선택)";
        }
        else // State
        {
            body += $"대상: {(c.targetsAlly ? "아군" : "적")} · 사거리 {c.range}칸\n";
            var parts = new List<string>();
            if (c.gainBlock > 0)   parts.Add($"방어도 +{c.gainBlock}");
            if (c.applyPoison > 0) parts.Add($"중독 +{c.applyPoison}");
            body += parts.Count > 0 ? string.Join(", ", parts) : "(효과 없음)";
        }
        body += $"\n\n발동 예정 시각: t{u.time:0}";
        tooltipBody.text = body;

        var rt = (RectTransform)tooltipGo.transform;
        float w = rt.sizeDelta.x, h = rt.sizeDelta.y;
        float x = Mathf.Clamp(screenPos.x, w * 0.5f + 8f, Screen.width - w * 0.5f - 8f);
        float y = screenPos.y + 16f;                              // pivot(0.5,0) → 기준점 위로
        if (y + h > Screen.height - 8f) y = screenPos.y - h - 16f; // 위로 넘치면 아래로
        rt.anchoredPosition = new Vector2(x, y);
        tooltipGo.SetActive(true);
        tooltipGo.transform.SetAsLastSibling();
    }

    void HideTooltip()
    {
        if (tooltipGo != null && tooltipGo.activeSelf) tooltipGo.SetActive(false);
    }

    static string KindKorean(CardKind k)
    {
        switch (k)
        {
            case CardKind.Attack: return "공격";
            case CardKind.Move:   return "이동";
            default:              return "상태";
        }
    }

    bool GetMouseScreenPos(out Vector2 pos)
    {
        var m = Mouse.current;
        if (m != null) { pos = m.position.ReadValue(); return true; }
        try { pos = (Vector2)Input.mousePosition; return true; }
        catch { pos = default; return false; }
    }

    static Font LoadKoreanFont()
    {
        try
        {
            // 윈도우에 흔한 한글 OS 폰트로 동적 폰트 생성 (글리프 런타임 렌더).
            return Font.CreateDynamicFontFromOSFont(
                new[] { "Malgun Gothic", "맑은 고딕", "Gulim", "굴림", "Dotum", "Batang", "Arial Unicode MS" }, 32);
        }
        catch { return null; }
    }

    // ================= 왼쪽 아래 "지금 사용 중인 카드" =================

    void BuildCurrentCardPanel()
    {
        var go = new GameObject("CurrentCard");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(popupRoot, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 0f); // 좌하단
        rt.pivot = new Vector2(0f, 0f);
        rt.anchoredPosition = new Vector2(24f, 24f);
        rt.sizeDelta = new Vector2(280f, 360f);
        rt.localScale = Vector3.one * 1.8f; // 좌하단 모서리 기준 1.8배 확대(비율 유지)
        go.AddComponent<Image>().color = new Color(0.05f, 0.06f, 0.09f, 0.96f);

        // 상단 띠(주인 색)
        var strip = new GameObject("strip");
        var srt = strip.AddComponent<RectTransform>();
        srt.SetParent(rt, false);
        srt.anchorMin = new Vector2(0f, 1f); srt.anchorMax = new Vector2(1f, 1f); srt.pivot = new Vector2(0.5f, 1f);
        srt.sizeDelta = new Vector2(0f, 10f); srt.anchoredPosition = Vector2.zero;
        curCardStrip = strip.AddComponent<Image>();
        curCardStrip.color = new Color(0.4f, 0.7f, 1f);

        var header = MakeTooltipText(rt, koFont, 16, FontStyle.Normal, new Vector2(0f, -16f), new Vector2(258f, 24f), TextAnchor.UpperCenter);
        header.color = new Color(0.7f, 0.7f, 0.75f);
        header.text = "지금 사용 중";

        // 종류 아이콘(크게)
        var iconGo = new GameObject("icon");
        var irt = iconGo.AddComponent<RectTransform>();
        irt.SetParent(rt, false);
        irt.anchorMin = irt.anchorMax = new Vector2(0.5f, 1f); irt.pivot = new Vector2(0.5f, 1f);
        irt.anchoredPosition = new Vector2(0f, -48f); irt.sizeDelta = new Vector2(96f, 96f);
        curCardIcon = iconGo.AddComponent<Image>();

        curCardTitle = MakeTooltipText(rt, koFont, 28, FontStyle.Bold, new Vector2(0f, -156f), new Vector2(262f, 84f), TextAnchor.UpperCenter);
        curCardBody  = MakeTooltipText(rt, koFont, 20, FontStyle.Normal, new Vector2(0f, -248f), new Vector2(252f, 104f), TextAnchor.UpperCenter);

        curCardGo = go;
        go.SetActive(false);
    }

    void ShowCurrentCard(Actor user, Card c)
    {
        if (curCardGo == null || c == null) return;
        bool isP = (user == player);

        KindVisual(c.kind, out Sprite icon, out Color kc, out _);
        curCardIcon.sprite = icon;
        curCardIcon.color = kc;
        curCardStrip.color = isP ? new Color(0.35f, 0.65f, 1f) : new Color(1f, 0.4f, 0.4f);

        curCardTitle.text = $"{c.name}\n[{KindKorean(c.kind)}] · {(isP ? "내 카드" : "적 카드")}";
        curCardTitle.color = isP ? new Color(0.7f, 0.85f, 1f) : new Color(1f, 0.65f, 0.65f);
        curCardBody.text = CardEffectText(c);

        curCardGo.SetActive(true);
        curCardGo.transform.SetAsLastSibling();
    }

    string CardEffectText(Card c)
    {
        string s = $"딜레이 {c.Delay:0.0} (작을수록 빠름)\n";
        if (c.kind == CardKind.Attack)
        {
            s += $"사거리 {c.range}칸 · 데미지 {c.damage}";
            if (c.isSlow) s += $"\n슬로우: 상대 차례 +{c.slowAmount:0}";
        }
        else if (c.kind == CardKind.Move)
        {
            s += $"이동: 최대 {c.moveRange}칸";
        }
        else
        {
            s += $"{(c.targetsAlly ? "아군" : "적")} 대상 · 사거리 {c.range}칸\n";
            var parts = new List<string>();
            if (c.gainBlock > 0)   parts.Add($"방어도 +{c.gainBlock}");
            if (c.applyPoison > 0) parts.Add($"중독 +{c.applyPoison}");
            s += parts.Count > 0 ? string.Join(", ", parts) : "(효과 없음)";
        }
        return s;
    }

    // ================= 데미지/미스 플로팅 팝업 =================

    void BuildPopupCanvas()
    {
        var go = new GameObject("PopupCanvas");
        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 60; // 타임라인 위
        // CanvasScaler 없음 → 좌표가 실제 스크린 픽셀 = WorldToScreenPoint 와 일치.
        popupRoot = go.transform;
    }

    // 액터 머리 위에 텍스트를 띄워 위로 올라가며 사라지게.
    void SpawnPopup(Actor target, string text, Color color, float fontSize)
    {
        if (uiFont == null || popupRoot == null) return;
        Vector3 world = ActorTr(target).position + Vector3.up * (HexSize * 0.9f);
        StartCoroutine(PopupRoutine(world, text, color, fontSize));
    }

    // 특정 헥사 칸 위에 텍스트를 띄움 (빈 칸 조준 미스 등 액터가 없는 위치용).
    void SpawnPopupAtHex(Hex h, string text, Color color, float fontSize)
    {
        if (uiFont == null || popupRoot == null) return;
        Vector3 world = PixelOf(h, -1f) + Vector3.up * (HexSize * 0.9f);
        StartCoroutine(PopupRoutine(world, text, color, fontSize));
    }

    IEnumerator PopupRoutine(Vector3 world, string text, Color color, float fontSize)
    {
        var go = new GameObject("Popup");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(popupRoot, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 0f); // 좌하단 기준 → anchoredPosition = 스크린 픽셀
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.sizeDelta = new Vector2(240f, 70f);

        var txt = go.AddComponent<Text>();
        txt.font = uiFont;
        txt.fontSize = Mathf.RoundToInt(fontSize);
        txt.fontStyle = FontStyle.Bold;
        txt.alignment = TextAnchor.MiddleCenter;
        txt.horizontalOverflow = HorizontalWrapMode.Overflow;
        txt.verticalOverflow = VerticalWrapMode.Overflow;
        txt.text = text;

        Vector2 basePos = (Vector2)Camera.main.WorldToScreenPoint(world);
        float dur = 0.9f, e = 0f;
        while (e < dur)
        {
            e += Time.deltaTime;
            float k = Mathf.Clamp01(e / dur);
            rt.anchoredPosition = basePos + new Vector2(0f, 70f * k); // 위로 떠오름
            var c = color; c.a = 1f - k * k;                          // 끝에서 빠르게 페이드
            txt.color = c;
            rt.localScale = Vector3.one * Mathf.Lerp(1.15f, 0.9f, k);
            yield return null;
        }
        Destroy(go);
    }

    static Font LoadBuiltinFont()
    {
        Font f = null;
        try { f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch { }
        if (f == null) { try { f = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { } }
        return f;
    }

    // 위를 향한 정삼각형 (공격 아이콘).
    Sprite MakeTriangleSprite(int size, int ppu)
    {
        var verts = new[]
        {
            new Vector2(size * 0.5f, size * 0.94f), // 위 꼭짓점
            new Vector2(size * 0.06f, size * 0.12f), // 좌하
            new Vector2(size * 0.94f, size * 0.12f), // 우하
        };
        return MakeConvexSprite(size, size, verts, ppu);
    }

    // 마름모(45° 회전 사각형, 이동 아이콘).
    Sprite MakeDiamondSprite(int size, int ppu)
    {
        float c = size * 0.5f, r = size * 0.46f;
        var verts = new[]
        {
            new Vector2(c, c + r), new Vector2(c + r, c),
            new Vector2(c, c - r), new Vector2(c - r, c),
        };
        return MakeConvexSprite(size, size, verts, ppu);
    }

    // 볼록 다각형을 흰색으로 채운 스프라이트 (틴트로 색 입힘).
    Sprite MakeConvexSprite(int w, int h, Vector2[] verts, int ppu)
    {
        var tex = NewTex(w, h);
        var px = new Color32[w * h];
        var white = new Color32(255, 255, 255, 255);
        var clear = new Color32(0, 0, 0, 0);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            px[y * w + x] = InsideConvex(new Vector2(x + 0.5f, y + 0.5f), verts) ? white : clear;
        tex.SetPixels32(px);
        tex.Apply();
        return Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), ppu);
    }

    // ================= 헥사 거리 자가 검증 =================

    void RunDistanceTests()
    {
        Debug.Log("---------------- 헥사 거리 자가 검증 ----------------");
        var cases = new (int q1, int r1, int q2, int r2, int expected)[]
        {
            (0, 0,  0, 0,  0),
            (0, 0,  1, 0,  1),
            (0, 0,  0, 1,  1),
            (0, 0, -1, 0,  1),
            (0, 0,  3, 0,  3),
            (0, 0,  0, 3,  3),
            (0, 0,  3,-3,  3),
            (0, 0,  2,-1,  2),
            (1,-1, -1, 1,  2),
            (2, 2,  2, 0,  2),
        };
        int pass = 0;
        foreach (var c in cases)
        {
            var a = new Hex(c.q1, c.r1);
            var b = new Hex(c.q2, c.r2);
            int got = Hex.Distance(a, b);
            int gotBack = Hex.Distance(b, a);
            bool ok = (got == c.expected) && (gotBack == c.expected);
            if (ok) pass++;
            Debug.Log($"  [{(ok ? "PASS" : "FAIL")}] dist({a}, {b}) = {got} (기대 {c.expected}{(gotBack != got ? $", 역방향 {gotBack}" : "")})");
        }
        Debug.Log($"---------------- 검증 결과: {(pass == cases.Length ? $"통과 {pass}/{cases.Length}" : $"실패! {pass}/{cases.Length}")} ----------------");
    }
}
