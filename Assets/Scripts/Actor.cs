using System.Collections.Generic;

// 액터: 플레이어/적 공용 (설계 철학: 둘 다 같은 부품으로 돌아간다).
// 화면 코드에서도 위치/HP 를 읽으므로 최상위 public 으로 분리.

public class Actor
{
    public string     name;
    public List<Card> deck;
    public int        deckIndex;   // 지금 발동할 카드 인덱스 (덱을 순환)
    public float      nextTime;    // 시간선 위 "다음 행동 시각"
    public int        actionCount; // 이번 라운드에 몇 번 행동했나
    public Hex        pos;         // 헥사 좌표 (q, r)
    public int        hp;          // 현재 체력 (0 이하 → 전투불능)
    public int        block;       // 방어도 (데미지를 먼저 흡수, 라운드 종료 시 초기화)
    public int        poison;      // 중독 스택 (라운드 종료 시 그만큼 피해 + 1 감소)

    public Actor(string name, Hex start, int hp, List<Card> deck)
    {
        this.name = name;
        this.pos = start;
        this.hp = hp;
        this.deck = deck;
        this.deckIndex = 0;
        this.nextTime = 0f; // 라운드 시작 시 둘 다 t=0 에서 대기
        this.actionCount = 0;
    }

    public Card CurrentCard => deck[deckIndex];

    public void AdvanceDeck()
    {
        deckIndex = (deckIndex + 1) % deck.Count; // 덱 끝나면 다시 처음부터(리셔플 단순화)
    }

    public bool IsDead => hp <= 0;
}
