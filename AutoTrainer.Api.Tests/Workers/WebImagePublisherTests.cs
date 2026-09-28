using System.Collections.Concurrent;
using AutoTrainer.Api.Workers;
using Xunit;

namespace AutoTrainer.Api.Tests.Workers;

public class WebImagePublisherTests
{
    private sealed class Rig
    {
        private readonly List<string> _published = [];

        public Rig()
        {
            Publisher = new WebImagePublisher(path => Complete.ContainsKey(path), TimeProvider.System);
            Publisher.Published += path => { lock (_published) { _published.Add(path); } };
        }

        public WebImagePublisher Publisher { get; }

        public ConcurrentDictionary<string, bool> Complete { get; } = new();

        public IReadOnlyList<string> Published
        {
            get { lock (_published) { return [.. _published]; } }
        }

        public void WaitForPublished(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Published.Count < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"expected {count} published, saw {Published.Count}");
                Thread.Sleep(5);
            }
        }
    }

    [Fact]
    public void AlreadyComplete_IsPublishedWithoutWaitingForTheNextImage()
    {
        var rig = new Rig();
        rig.Complete["a.png"] = true;

        rig.Publisher.OnImageAppeared("a.png");

        Assert.Equal(["a.png"], rig.Published);
    }

    [Fact]
    public void CompletesLater_IsPublishedByThePoll()
    {
        var rig = new Rig();
        rig.Publisher.OnImageAppeared("a.png");
        Thread.Sleep(50);
        Assert.Empty(rig.Published);

        rig.Complete["a.png"] = true;

        rig.WaitForPublished(1);
        Assert.Equal(["a.png"], rig.Published);
    }

    [Fact]
    public void NeverCompletes_IsPublishedWhenTheNextImageAppears()
    {
        var rig = new Rig();
        rig.Publisher.OnImageAppeared("a.png");

        rig.Publisher.OnImageAppeared("b.png");

        Assert.Equal(["a.png"], rig.Published);
    }

    [Fact]
    public void PublishedByPoll_IsNotPublishedAgainWhenTheNextImageAppears()
    {
        var rig = new Rig();
        rig.Publisher.OnImageAppeared("a.png");
        rig.Complete["a.png"] = true;
        rig.WaitForPublished(1);

        rig.Publisher.OnImageAppeared("b.png");
        rig.Complete["b.png"] = true;
        rig.WaitForPublished(2);
        Thread.Sleep(50);

        Assert.Equal(["a.png", "b.png"], rig.Published);
    }

    [Fact]
    public void SupersededWhileIncomplete_ThenCompleting_IsNotPublishedTwice()
    {
        var rig = new Rig();
        rig.Publisher.OnImageAppeared("a.png");
        rig.Publisher.OnImageAppeared("b.png");

        rig.Complete["a.png"] = true;
        rig.Complete["b.png"] = true;
        rig.WaitForPublished(2);
        Thread.Sleep(50);

        Assert.Equal(["a.png", "b.png"], rig.Published);
    }

    [Fact]
    public void SameImageTwice_IsPublishedOnce()
    {
        var rig = new Rig();
        rig.Publisher.OnImageAppeared("a.png");
        rig.Publisher.OnImageAppeared("a.png");

        rig.Complete["a.png"] = true;
        rig.WaitForPublished(1);
        Thread.Sleep(50);

        Assert.Equal(["a.png"], rig.Published);
    }

    // Many images racing their own polls: whatever proves each complete, the published sequence must be the
    // appearance order with no repeats.
    [Fact]
    public void RapidImages_ArePublishedInOrderAndOnlyOnce()
    {
        var rig = new Rig();
        var names = Enumerable.Range(0, 200).Select(i => $"{i:D3}.png").ToList();

        foreach (var name in names)
        {
            rig.Publisher.OnImageAppeared(name);
            if (name.EndsWith("5.png", StringComparison.Ordinal)) { Thread.Sleep(1); }
            rig.Complete[name] = true;
        }

        rig.WaitForPublished(names.Count);
        Thread.Sleep(50);

        Assert.Equal(names, rig.Published);
    }
}
