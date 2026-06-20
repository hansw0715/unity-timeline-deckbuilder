using UnityEngine;

// =============================================================
// 제작 순서 1번: 육각 그리드 좌표계 (axial / 렌더링 없음)
//
// redblobgames 헥사 가이드 기준 axial 좌표 (q, r).
//  - 거리: axial distance = (|dq| + |dq+dr| + |dr|) / 2
//  - 6방향 벡터: 이동 카드가 한 칸씩 움직일 때 쓰는 방향들.
// 화면에 그리지 않고 순수 좌표/거리 계산만 담당하는 값 타입.
// =============================================================

public struct Hex : System.IEquatable<Hex>
{
    public int q;
    public int r;

    public Hex(int q, int r)
    {
        this.q = q;
        this.r = r;
    }

    // 좌표 합 (이동 = 현재 위치 + 방향 벡터)
    public static Hex operator +(Hex a, Hex b) => new Hex(a.q + b.q, a.r + b.r);
    public static Hex operator -(Hex a, Hex b) => new Hex(a.q - b.q, a.r - b.r);

    // redblobgames axial distance 공식.
    // (cube 거리 = (|x|+|y|+|z|)/2 를 axial 로 환산. z = -q-r 이므로
    //  dz = -(dq) - (dr), |dz| = |dq + dr|.)
    public static int Distance(Hex a, Hex b)
    {
        int dq = a.q - b.q;
        int dr = a.r - b.r;
        return (Mathf.Abs(dq) + Mathf.Abs(dq + dr) + Mathf.Abs(dr)) / 2;
    }

    public int DistanceTo(Hex other) => Distance(this, other);

    // axial (q,r) → 화면 픽셀/월드 위치 (redblobgames hex-to-pixel, pointy-top).
    //   x = size * √3 * (q + r/2)
    //   y = size * 3/2 * r
    // size = 헥사 외접반지름(중심→꼭짓점). Unity는 y가 위쪽이라, r 이 커질수록
    // 화면 아래로 내려가도록 y 부호를 뒤집어 위에서 내려다보는 격자처럼 보이게 한다.
    public Vector2 ToPixel(float size)
    {
        float x = size * Mathf.Sqrt(3f) * (q + r / 2f);
        float y = size * 1.5f * r;
        return new Vector2(x, -y);
    }

    // 화면/월드 위치 → axial (q,r) (redblobgames pixel-to-hex, pointy-top).
    // ToPixel 에서 y 를 뒤집었으므로 여기서도 py 부호를 되돌린 뒤 공식 적용,
    // 분수 좌표를 cube 라운딩으로 가장 가까운 헥사에 스냅.
    public static Hex FromPixel(Vector2 world, float size)
    {
        float px = world.x;
        float py = -world.y; // Unity y-up 뒤집기 복원 → redblobgames y-down 기준
        float fq = (Mathf.Sqrt(3f) / 3f * px - 1f / 3f * py) / size;
        float fr = (2f / 3f * py) / size;
        return AxialRound(fq, fr);
    }

    // 분수 axial → 가장 가까운 정수 헥사 (cube 좌표 반올림 + 보정).
    static Hex AxialRound(float fq, float fr)
    {
        float fs = -fq - fr;
        int rq = Mathf.RoundToInt(fq);
        int rr = Mathf.RoundToInt(fr);
        int rs = Mathf.RoundToInt(fs);
        float dq = Mathf.Abs(rq - fq);
        float dr = Mathf.Abs(rr - fr);
        float ds = Mathf.Abs(rs - fs);
        // 반올림 오차가 가장 큰 축을 나머지 둘로부터 다시 계산 (q+r+s=0 유지).
        if (dq > dr && dq > ds) rq = -rr - rs;
        else if (dr > ds)       rr = -rq - rs;
        return new Hex(rq, rr);
    }

    // HashSet/Dictionary 키로 쓰기 위한 값 동등성.
    public bool Equals(Hex o) => q == o.q && r == o.r;
    public override bool Equals(object o) => o is Hex h && Equals(h);
    public override int GetHashCode() => q * 31 + r;
    public static bool operator ==(Hex a, Hex b) => a.q == b.q && a.r == b.r;
    public static bool operator !=(Hex a, Hex b) => !(a == b);

    // axial 6방향 벡터 (redblobgames 표준 순서).
    // 인덱스 0~5: E, NE, NW, W, SW, SE (pointy-top 기준 명칭, 로직은 방향과 무관).
    public static readonly Hex[] Directions =
    {
        new Hex(+1,  0), new Hex(+1, -1), new Hex( 0, -1),
        new Hex(-1,  0), new Hex(-1, +1), new Hex( 0, +1),
    };

    // 방향 인덱스(0~5)로 한 칸 이동한 좌표.
    public Hex Neighbor(int directionIndex)
    {
        return this + Directions[((directionIndex % 6) + 6) % 6];
    }

    public override string ToString() => $"(q={q}, r={r})";
}
