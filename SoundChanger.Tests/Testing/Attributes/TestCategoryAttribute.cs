using Xunit.v3;

namespace SoundChanger.Tests.Testing.Attributes;

public enum TestCategory
{
    Unit,
    Integration,
    Persistence,
    AudioDsp,
    Perf
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class TestCategoryAttribute(TestCategory category) : Attribute, ITraitAttribute
{
    public TestCategory Category { get; } = category;

    public IReadOnlyCollection<KeyValuePair<string, string>> GetTraits() =>
        [new KeyValuePair<string, string>("Category", Category.ToString())];
}
