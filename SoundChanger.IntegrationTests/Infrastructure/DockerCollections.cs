namespace SoundChanger.IntegrationTests.Infrastructure;

public static class DockerCollections
{
    public const string Default = "DockerDefault";
    public const string Isolated = "DockerIsolated";
}

[CollectionDefinition(DockerCollections.Default)]
public sealed class DefaultDockerCollection : ICollectionFixture<SoundChangerDockerFixture>;

[CollectionDefinition(DockerCollections.Isolated)]
public sealed class IsolatedDockerCollection : ICollectionFixture<IsolatedDockerFixture>;
