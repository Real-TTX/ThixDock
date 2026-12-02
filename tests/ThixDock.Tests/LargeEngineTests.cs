using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// What a real, big engine showed (a Docker Desktop with 139 containers, 51 stacks, 366 volumes): the health checks of its containers send ten
/// exec events a second, which must not reach the pages; an image that lost its tag shows as its short ID; the pages of a grouped table count
/// rows, not headings, and repeat the heading of a stack that goes on over the next page.
/// </summary>
public sealed class LargeEngineTests
{
    [Theory]
    [InlineData("exec_create: /bin/sh -c curl -f http://localhost/health")]
    [InlineData("exec_start: /bin/sh -c curl -f http://localhost/health")]
    [InlineData("exec_die")]
    [InlineData("attach")]
    [InlineData("resize")]
    [InlineData("top")]
    [InlineData("archive-path")]
    public void The_own_processes_of_a_container_are_no_change(string action)
    {
        Assert.True(EngineEvents.ChangesNothingShown(Event("container", action)));
    }

    [Theory]
    [InlineData("container", "start")]
    [InlineData("container", "die")]
    [InlineData("container", "health_status: unhealthy")]
    [InlineData("container", "destroy")]
    [InlineData("image", "pull")]
    [InlineData("volume", "create")]
    [InlineData("network", "connect")]
    public void Real_changes_reach_the_pages(string type, string action)
    {
        Assert.False(EngineEvents.ChangesNothingShown(Event(type, action)));
    }

    [Fact]
    public void Exec_events_are_not_raised()
    {
        var raised = new List<EngineEvent>();
        void OnHappened(object? sender, EngineEvent engineEvent) => raised.Add(engineEvent);
        EngineEvents.Happened += OnHappened;
        try
        {
            EngineEvents.Raise(Event("container", "exec_start: sh"));
            EngineEvents.Raise(Event("container", "start"));
        }
        finally
        {
            EngineEvents.Happened -= OnHappened;
        }

        Assert.Equal(["start"], raised.Select(engineEvent => engineEvent.Action));
    }

    [Fact]
    public void An_image_without_its_tag_shows_as_its_short_ID()
    {
        Assert.Equal("ff87138949ad", new ContainerInfo { Image = "sha256:ff87138949ad9a46f32ff23bd6852b52ce024a13dffe9b4087be98292cdd3b4f" }.ImageName);
        Assert.Equal("matgit:local", new ContainerInfo { Image = "matgit:local" }.ImageName);
        Assert.Equal("", new ContainerInfo().ImageName);
    }

    [Fact]
    public void The_pages_of_a_grouped_table_count_rows_and_repeat_the_heading()
    {
        var shop = new TableGroup("shop", "shop", "");
        var blog = new TableGroup("blog", "blog", "");
        object[] items = [shop, "shop-1", "shop-2", "shop-3", blog, "blog-1", "single"];

        var pages = DataTable.Paginate(items, pageSize: 2);

        Assert.Equal(3, pages.Count);
        Assert.Equal([shop, "shop-1", "shop-2"], pages[0]);
        Assert.Equal([shop, "shop-3", blog, "blog-1"], pages[1]);
        Assert.Equal([blog, "single"], pages[2]); // the table itself knows no end of a group: ContainersPage gives the containers of no stack a heading of their own
    }

    [Fact]
    public void A_heading_without_rows_stays_and_an_empty_table_has_one_page()
    {
        var empty = new TableGroup("empty", "empty", "");
        Assert.Equal([[empty]], DataTable.Paginate([empty], pageSize: 50));
        Assert.Single(DataTable.Paginate([], pageSize: 50));
        Assert.Empty(DataTable.Paginate([], pageSize: 50)[0]);
    }

    private static EngineEvent Event(string type, string action) =>
        new(type, action, "0123456789abcdef", "web", DateTimeOffset.UnixEpoch, new Dictionary<string, string>());
}
