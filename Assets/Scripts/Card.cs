using UnityEngine;

// 카드 데이터. 화면 코드에서도 참조하므로 최상위 public.

public enum CardKind { Attack, Move, State }

public class Card
{
    public const float MIN_DELAY = 1f; // 0 이하 방지

    public string   name;
    public float    delay;       // 이 카드를 쓴 뒤 다음 차례까지 걸리는 시간 간격.
                                 // 작을수록 자주(빠르게) 돌아온다. (다음 시각 = 현재 시각 + delay)
    public CardKind kind;
    public int      range;       // (공격) 사거리 — 헥사 칸 수. 거리 ≤ range 면 명중
    public int      damage;      // (공격) 명중 시 대상 HP 감소량
    public bool     isSlow;      // (공격) 명중 시 상대의 다음 차례를 뒤로 민다(딜레이를 늘린다)
    public float    slowAmount;  // 상대 nextTime 에 더해줄 시간량
    public int      moveRange;   // (이동) 이동 가능 칸 수
    public int      gainBlock;   // (상태) 대상에게 부여할 방어도 (버프)
    public int      applyPoison; // (상태) 대상에게 부여할 중독 스택 (디버프)
    public bool     targetsAlly; // (상태) true=아군에게만 / false=적에게. 버프는 아군 전용.

    Card(string name, float delay, CardKind kind)
    {
        this.name = name;
        this.delay = Mathf.Max(delay, MIN_DELAY);
        this.kind = kind;
    }

    public float Delay => delay; // 다음 차례까지 간격 (덧셈에 그대로 사용)

    // 공격 카드 (사거리/데미지 + 슬로우 옵션)
    public static Card Attack(string name, float delay, int range, int damage,
                              bool isSlow = false, float slowAmount = 0f)
    {
        return new Card(name, delay, CardKind.Attack)
        {
            range = range, damage = damage, isSlow = isSlow, slowAmount = slowAmount
        };
    }

    // 이동 카드 (moveRange 칸까지 이동)
    public static Card Move(string name, float delay, int moveRange = 1)
    {
        return new Card(name, delay, CardKind.Move) { moveRange = Mathf.Max(1, moveRange) };
    }

    // 상태 카드 (사거리 안의 대상에게 시전).
    //  - 방어도(버프)는 아군에게만 (targetsAlly=true 강제).
    //  - 중독(디버프)은 사거리 안의 적에게.
    //  range: 시전 가능한 헥사 칸 수 (0 = 자신만).
    public static Card State(string name, float delay, int gainBlock = 0, int applyPoison = 0, int range = 0)
    {
        return new Card(name, delay, CardKind.State)
        {
            gainBlock = gainBlock,
            applyPoison = applyPoison,
            range = range,
            targetsAlly = (gainBlock > 0) // 방어도 부여 = 버프 → 아군 전용. 중독만이면 적 대상.
        };
    }
}
