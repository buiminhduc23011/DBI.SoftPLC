namespace DBI.Controller.SDK.Primitives;

/// <summary>Chốt RS. Reset ưu tiên khi cả hai tín hiệu cùng bật.</summary>
public class ResetDominantLatch
{
    public bool Q { get; private set; }
    public bool Update(bool set, bool reset) => Q = !reset && (set || Q);
    public void Reset() => Q = false;
}

/// <summary>Chốt SR. Set ưu tiên khi cả hai tín hiệu cùng bật.</summary>
public class SetDominantLatch
{
    public bool Q { get; private set; }
    public bool Update(bool set, bool reset) => Q = set || !reset && Q;
    public void Reset() => Q = false;
}
