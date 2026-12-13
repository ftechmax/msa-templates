using System.Net;
using ApplicationName.Shared.Commands;
using ApplicationName.Worker.Application;
using ApplicationName.Worker.Application.Documents;
using ApplicationName.Worker.Infrastructure;
using AutoFixture;
using AutoFixture.AutoFakeItEasy;
using FakeItEasy;
using MapsterMapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Shouldly;
using StackExchange.Redis;

namespace ApplicationName.Worker.Test.Infrastructure;

public class CacheInvalidationServiceTest
{
    private IFixture _fixture;

    private CacheInvalidationService _subjectUnderTest;


    [SetUp]
    public void Setup()
    {
        _fixture = new Fixture().Customize(new AutoFakeItEasyCustomization());
        _subjectUnderTest = _fixture.Create<CacheInvalidationService>();
    }

    [Test]
    public void TryParseProjectionKey_WhenValid_ReturnsPrefixAndId()
    {
        var id = Guid.NewGuid();
        var key = $"projections:example:{id:N}";

        var result = CacheInvalidationService.TryParseProjectionKey(key, out var prefix, out var parsedId);

        result.ShouldBeTrue();
        prefix.ShouldBe("example");
        parsedId.ShouldBe(id);
    }

    [Test]
    public void TryParseProjectionKey_WhenInvalid_ReturnsFalse()
    {
        var key = "projections:example:not-a-guid";

        var result = CacheInvalidationService.TryParseProjectionKey(key, out var prefix, out var parsedId);

        result.ShouldBeFalse();
        prefix.ShouldBe(string.Empty);
        parsedId.ShouldBe(Guid.Empty);
    }

    [Test]
    public async Task TryEnqueueKey_WhenQueueCompleted_DoesNotHoldKey()
    {
        var key = $"projections:example:{Guid.NewGuid():N}";

        await _subjectUnderTest.StopAsync(CancellationToken.None);

        _subjectUnderTest.TryEnqueueKey(key).ShouldBeFalse();
        _subjectUnderTest.IsQueuedOrRunning(key).ShouldBeFalse();
    }

    [Test]
    public void TryEnqueueKey_WhenDuplicate_DoesNotEnqueueAgain()
    {
        var key = $"projections:example:{Guid.NewGuid():N}";

        _subjectUnderTest.TryEnqueueKey(key).ShouldBeTrue();
        _subjectUnderTest.TryEnqueueKey(key).ShouldBeFalse();
    }

    [TestCase(ConnectionType.Interactive, true)]
    [TestCase(ConnectionType.Subscription, false)]
    public void OnConnectionRestored_RequestsRebuildForInteractiveOnly(ConnectionType connectionType, bool expected)
    {
        var args = new ConnectionFailedEventArgs(
            this, new DnsEndPoint("cache", 6379), connectionType, ConnectionFailureType.None, null, "test");

        _subjectUnderTest.OnConnectionRestored(this, args);

        _subjectUnderTest.IsRebuildPending.ShouldBe(expected);
    }

    [Test]
    public async Task RebuildUntilCompleteAsync_WhenDocumentChangesDuringRebuild_WritesLatestLast()
    {
        var command = _fixture.Create<CreateExampleCommand>();
        var original = new ExampleDocument(command);
        var changed = new ExampleDocument(command);
        changed.Handle(_fixture.Create<UpdateExampleCommand>() with { Id = changed.Id });

        var snapshots = new Queue<DocumentBase[]>([[original], [changed], [changed]]);
        var (service, repository, cache) = CreateRebuildService();
        A.CallTo(() => repository.GetAllByTypeAsync(typeof(ExampleDocument)))
            .ReturnsLazily(() => (IEnumerable<DocumentBase>)snapshots.Dequeue());

        var written = new List<object>();
        A.CallTo(() => cache.SetAsync(A<string>._, A<object>._, A<TimeSpan?>._))
            .Invokes((string _, object projection, TimeSpan? _) => written.Add(projection));

        await service.RebuildUntilCompleteAsync(CancellationToken.None);

        written.ShouldBe([original, changed]);
        snapshots.ShouldBeEmpty();
    }

    [Test]
    public async Task RebuildUntilCompleteAsync_ClearsDtoCachesAfterProjections()
    {
        var document = new ExampleDocument(_fixture.Create<CreateExampleCommand>());
        var (service, repository, cache) = CreateRebuildService();
        A.CallTo(() => repository.GetAllByTypeAsync(typeof(ExampleDocument)))
            .Returns(new DocumentBase[] { document });

        await service.RebuildUntilCompleteAsync(CancellationToken.None);

        A.CallTo(() => cache.SetAsync($"projections:example:{document.Id:N}", A<object>._, A<TimeSpan?>._))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => cache.RemoveAsync($"example:details:{document.Id:N}")).MustHaveHappenedOnceExactly())
            .Then(A.CallTo(() => cache.RemoveAsync("example:collection")).MustHaveHappenedOnceExactly());
    }

    [Test]
    public async Task RebuildUntilCompleteAsync_WhenRebuildFails_Retries()
    {
        var document = new ExampleDocument(_fixture.Create<CreateExampleCommand>());
        var (service, repository, cache) = CreateRebuildService();
        A.CallTo(() => cache.SetAsync(A<string>._, A<object>._, A<TimeSpan?>._))
            .Throws(new RedisServerException(RedisErrorKind.Loading, CommandFlags.None, "LOADING Valkey is loading the dataset in memory")).Once();
        A.CallTo(() => repository.GetAllByTypeAsync(typeof(ExampleDocument)))
            .Returns(new DocumentBase[] { document });

        await service.RebuildUntilCompleteAsync(CancellationToken.None);

        A.CallTo(() => cache.SetAsync(A<string>._, A<object>._, A<TimeSpan?>._)).MustHaveHappenedTwiceExactly();
        A.CallTo(() => cache.RemoveAsync("example:collection")).MustHaveHappenedOnceExactly();
    }

    private static (CacheInvalidationService Service, IDocumentRepository Repository, IProtoCacheRepository Cache) CreateRebuildService()
    {
        var repository = A.Fake<IDocumentRepository>();
        var cache = A.Fake<IProtoCacheRepository>();
        var mapper = A.Fake<IMapper>();
        A.CallTo(() => mapper.Map(A<object>._, A<Type>._, A<Type>._))
            .ReturnsLazily((object source, Type _, Type _) => source);

        var provider = new ServiceCollection()
            .AddSingleton(repository)
            .AddSingleton(cache)
            .BuildServiceProvider();

        var service = new CacheInvalidationService(
            A.Fake<IConnectionMultiplexer>(),
            provider,
            mapper,
            new DatabaseReadiness(),
            NullLogger<CacheInvalidationService>.Instance);

        return (service, repository, cache);
    }
}
