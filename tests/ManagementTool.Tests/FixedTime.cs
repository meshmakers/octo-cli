namespace ManagementTool.Tests;

/// <summary>A clock that always answers the same instant.</summary>
internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
