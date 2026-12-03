using CrestCore.Application;
using CrestCore.Contracts;
using CrestCore.Domain;

using Xunit;

namespace CrestCore.Tests;

/// Pages an engine opens by itself, links it asks the core about, and links it
/// stages for a Peek's first load: the core decides where an offered page
/// goes and refuses what a Space may not take, answers what a link does by
/// the link rules, and routes a staged link only to a page of its source's
/// engine and profile.
public sealed partial class BrowserContractsTests {
    /// A current tab showing `url`, opened and shown in `window`, with a live
    /// page of its own there.
    private static (Guid Tab, Guid Page) LiveTab(CrestApp app, Engine engine, Guid workspace, Guid window, Guid space,
        string url = "https://source.example/") {
        var (tab, page) = (Guid.NewGuid(), Guid.NewGuid());
        app.Send(new OpenTab(workspace, window, space, tab, new TabContent(url, View: null, Title: null),
            TabPlacement.Current, AfterTabId: null, Shows: true));
        app.Send(new OpenPage(page, workspace, space, tab, window));
        app.Report(engine, new PageCreated(page));
        return (tab, page);
    }

    /// The current tabs of a Space, in order.
    private static List<TabState> CurrentTabs(CrestApp app, Guid workspace, Guid space) =>
        [.. app.Workspace(workspace).Current.Spaces.Single(held => held.Id == space).Tabs.Where(tab => tab.Placement == TabPlacement.Current)];

    /// The tab `window` shows in `space`, as the last window change says.
    private static Guid? ShownTab(IReadOnlyList<Change> changes, Guid window, Guid space) =>
        changes.OfType<WindowChanged>().Last(change => change.Window.Id == window).Window.ShownTabs
            .SingleOrDefault(shown => shown.SpaceId == space)?.TabId;

    /// A pinned tab a group shares keeps one page, which the Space its window
    /// shows uses: what the page opens goes to that Space while it shows the
    /// page, and to the page's own Space once the window shows another.
    [Fact]
    public void ASharedPinsPageOpensTabsAndQuickWindowsInTheSpaceShowingIt() {
        var (work, client, personal, profile, pin) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var session = SessionOf(
            SpaceOf(work, profile, "Work", tabs: [TabOf(pin, placement: "pinned")]),
            Joined(SpaceOf(client, Guid.NewGuid(), "Client"), work, profile, at: 100),
            SpaceOf(personal, Guid.NewGuid(), "Personal"));
        var (app, engine, binding, workspace, window) = PageHost(session);
        using var disposal = app;
        var source = Guid.NewGuid();
        app.Send(new ShowTab(window, work, pin));
        app.Send(new OpenPage(source, workspace, work, pin, window));
        app.Report(engine, new PageCreated(source));
        app.Send(new ShowSpace(window, client));
        app.Send(new ShowTab(window, client, pin));
        app.Drain();

        var tabOffer = Guid.NewGuid();
        app.Report(engine, new PageOffered(tabOffer, profile, source, WindowId: null, SpaceId: null,
            "https://tab.example/", Foreground: false));
        var tab = Assert.Single(app.Drain().OfType<OfferedPageAdopted>());
        Assert.Equal((window, client), (tab.WindowId, tab.SpaceId));
        Assert.Contains(CurrentTabs(app, workspace, client), item => item.Id == tab.TabId);
        Assert.DoesNotContain(CurrentTabs(app, workspace, work), item => item.Id == tab.TabId);

        app.Report(engine, new PageOffered(Guid.NewGuid(), profile, source, WindowId: null, SpaceId: work,
            "https://popup.example/", Foreground: true));
        var popup = Assert.Single(app.Drain().OfType<OfferedWindowAdopted>());
        Assert.Equal((window, client, source), (popup.WindowId, popup.SpaceId, popup.SourcePageId));

        app.Send(new ShowSpace(window, personal));
        app.Report(engine, new PageOffered(Guid.NewGuid(), profile, source, WindowId: null, SpaceId: null,
            "https://background.example/", Foreground: false));
        var background = Assert.Single(app.Drain().OfType<OfferedPageAdopted>());
        Assert.Equal((window, work), (background.WindowId, background.SpaceId));
    }

    [Fact]
    public void WindowsDiscardsAnOfferedExternalApplicationTargetWithoutOpeningATab() {
        var session = SavedSession().Document["session"]!;
        var spaceState = session["spaces"]![0]!;
        var space = SpaceId(spaceState);
        var (app, engine, binding, workspace, window) = PageHost(session, platform: DevicePlatform.Windows);
        using var disposal = app;
        var (tab, source) = LiveTab(app, engine, workspace, window, space);
        var tabs = CurrentTabs(app, workspace, space).Select(held => held.Id).ToArray();
        var offer = Guid.NewGuid();

        app.Report(engine, new PageOffered(offer, ProfileId(spaceState), source, WindowId: null,
            SpaceId: null, "mailto:person@example.com?subject=Example", Foreground: true));

        Assert.Empty(app.Drain().OfType<OfferedPageAdopted>());
        Assert.Equal(new RejectOfferedPage(offer), binding.Commands[^1]);
        Assert.Equal(tabs, CurrentTabs(app, workspace, space).Select(held => held.Id));
        Assert.Contains(tab, tabs);
    }

    /// A reloaded interface sees who still has to present each popup.
    [Fact]
    public void WindowsPopupHandoffSurvivesReloadAndReleasesPagesWhenTheirOwnerGoes() {
        var session = SavedSession().Document["session"]!;
        var spaceState = session["spaces"]![0]!;
        var space = SpaceId(spaceState);
        var (app, engine, _, workspace, window) = PageHost(session, platform: DevicePlatform.Windows);
        using var disposal = app;
        var (tab, source) = LiveTab(app, engine, workspace, window, space);
        OfferedWindowAdopted OfferPopup() {
            app.Report(engine, new PageOffered(Guid.NewGuid(), ProfileId(spaceState), source, WindowId: null,
                SpaceId: space, "https://popup.example/", Foreground: true));
            var adoption = Assert.Single(app.Drain().OfType<OfferedWindowAdopted>());
            app.Report(engine, new PageCreated(adoption.PageId));
            return adoption;
        }
        var pending = OfferPopup();
        var opened = OfferPopup();
        var frame = Guid.NewGuid();
        app.Send(new AssignOfferedWindow(opened.PageId, frame));
        app.Send(new CompleteOfferedWindow(opened.PageId, frame));
        var assigned = opened with { ShellWindowId = frame };
        var notices = app.Query(new CatchUp()).Changes.OfType<OfferedWindowAdopted>().ToArray();
        Assert.Equal(2, notices.Length);
        Assert.Contains(pending, notices);
        Assert.Contains(assigned, notices);

        var changes = app.Send(new CloseTab(workspace, window, space, tab));
        Assert.Contains(new PageRemoved(pending.PageId), changes);
        Assert.Equal(assigned, Assert.Single(app.Query(new CatchUp()).Changes.OfType<OfferedWindowAdopted>()));

        app.Report(engine, new PageClosed(assigned.PageId, RestoreState: null));
        Assert.Contains(new PageRemoved(assigned.PageId), app.Drain());
        Assert.Empty(app.Query(new CatchUp()).Changes.OfType<OfferedWindowAdopted>());
    }

    [Fact]
    public void SweepingTheLastPopupOnAnEngineUpdatesItsOfferInTheSameTurn() {
        var session = SavedSession().Document["session"]!;
        var (app, _, _, workspace, window) = PageHost(session, platform: DevicePlatform.Windows);
        using var disposal = app;
        var other = app.RegisterEngine(new EngineRegistration(EngineKind.Chromium,
            [.. EngineCapability.Required, EngineCapability.Inspector], IsDefault: false), _ => { });
        var spaceState = session["spaces"]![0]!;
        var space = SpaceId(spaceState);
        var origin = new SiteOrigin("https", "source.example", 443);
        app.Send(new ChooseSiteEngine(space, origin, EngineKind.Chromium));
        var (_, source) = LiveTab(app, other, workspace, window, space);
        app.Report(other, new PageOffered(Guid.NewGuid(), ProfileId(spaceState), source, WindowId: null,
            SpaceId: space, "https://popup.example/", Foreground: true));
        var popup = Assert.Single(app.Drain().OfType<OfferedWindowAdopted>());
        Assert.Contains(EngineCapability.Inspector, app.PublishedEngines.Offered);

        var changes = app.Send(new ReleasePage(source, KeepsState: false));
        Assert.Contains(new PageRemoved(popup.PageId), changes);
        Assert.DoesNotContain(EngineCapability.Inspector, Assert.Single(changes.OfType<EnginesChanged>()).Roster.Offered);
        Assert.DoesNotContain(EngineCapability.Inspector,
            Assert.Single(app.Query(new CatchUp()).Changes.OfType<EnginesChanged>()).Roster.Offered);
    }

    [Fact]
    public void OnlyTheClaimingFrameCompletesAnOfferedWindowAndIncompleteClaimsExpire() {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var app = new CrestApp(new AppConfiguration(null, DevicePlatform.Windows), clock, new TestIds());
        var engine = app.RegisterEngine(new EngineRegistration(EngineKind.Chromium, EngineCapability.Required, IsDefault: true), _ => { });
        var session = SavedSession().Document["session"]!;
        var workspace = TestWorkspaces.Open(app, session);
        var window = Guid.NewGuid();
        app.Send(new OpenWindow(window, workspace, Saved: false, null, null, [], RestoresTabs: true));
        var spaceState = session["spaces"]![0]!;
        var space = SpaceId(spaceState);
        var (_, source) = LiveTab(app, engine, workspace, window, space);
        app.Report(engine, new PageOffered(Guid.NewGuid(), ProfileId(spaceState), source, WindowId: null,
            SpaceId: space, "https://popup.example/", Foreground: true));
        var popup = Assert.Single(app.Drain().OfType<OfferedWindowAdopted>());
        var frame = Guid.NewGuid();
        var otherFrame = Guid.NewGuid();
        app.Send(new AssignOfferedWindow(popup.PageId, frame));
        app.Send(new AssignOfferedWindow(popup.PageId, otherFrame));
        app.Send(new CompleteOfferedWindow(popup.PageId, otherFrame));
        Assert.Equal(frame, Assert.Single(app.Query(new CatchUp()).Changes.OfType<OfferedWindowAdopted>()).ShellWindowId);

        clock.Now += TimeSpan.FromMinutes(1);
        var changes = app.Send(new OpenWindow(window, workspace, Saved: false, null, null, [], RestoresTabs: true));
        Assert.Contains(new PageRemoved(popup.PageId), changes);
        Assert.NotNull(app.Pages.Hosted(source));
    }

    [Fact]
    public void APersonsQuickWindowOwnsItsPageAcrossReloadAndNativeClose() {
        var session = SavedSession().Document["session"]!;
        var (app, engine, binding, workspace, window) = PageHost(session, platform: DevicePlatform.Windows);
        using var disposal = app;
        var frame = Guid.NewGuid();
        var space = SpaceId(session["spaces"]![0]!);
        var open = new OpenQuickWindowPage(frame, workspace, space, window);
        app.Send(open);
        app.Send(open);
        Assert.Equal(frame, Assert.Single(binding.Commands.OfType<CreatePage>()).WindowId);
        app.Report(engine, new PageCreated(frame));
        app.Drain();
        app.Report(engine, new PageCreationFailed(frame));
        Assert.Empty(app.Drain());
        app.Send(new ReleaseQuickWindowPage(frame, Guid.NewGuid()));
        Assert.NotNull(app.Pages.Hosted(frame));
        app.Report(engine, new PageClosed(frame, RestoreState: null));
        Assert.Contains(new PageRemoved(frame), app.Drain());
        Assert.Null(app.Pages.Hosted(frame));
    }

    [Fact]
    public void AStandaloneQuickWindowDoesNotNeedAnOpenBrowserWindow() {
        var session = SavedSession().Document["session"]!;
        var (app, engine, binding, workspace, window) = PageHost(session, platform: DevicePlatform.Windows);
        using var disposal = app;
        app.Send(new CloseWindow(window));
        var frame = Guid.NewGuid();
        var space = Assert.IsType<Guid>(app.Query(new StandaloneQuickWindowSpace()).SpaceId);

        var opened = app.Send(new OpenQuickWindowPage(frame, workspace, space, WindowId: null));

        Assert.Equal(frame, Assert.Single(opened.OfType<PageOpened>()).Page.WindowId);
        Assert.Equal(frame, Assert.Single(binding.Commands.OfType<CreatePage>()).WindowId);
        Assert.True(app.Query(new WindowToReopen([frame])).OpensWindow);

        app.Report(engine, new PageCreated(frame));
        const string address = "https://standalone.example/";
        var origin = new PaletteOrigin(frame, space, TabId: null, PageId: frame, PaletteSurface.Detached);
        var rows = Ranked(app.Query(Matching(origin, address)));
        var move = Assert.Single(rows.Select(row => row.Primary.Move).OfType<PaletteNativeOpenMove>(),
            move => move.Address == address);
        Assert.Equal(origin, move.Origin);
        var otherFrame = origin with { WindowId = Guid.NewGuid() };
        Assert.IsType<WindowNotOpen>(Assert.Throws<Rejected>(() =>
            app.Query(Matching(otherFrame, address))).Rejection);

        app.Send(new ReleaseQuickWindowPage(frame, frame));
        Assert.Equal(new ClosePage(frame, KeepsState: false), binding.Commands[^1]);
    }

    [Fact]
    public void ARefusedQuickWindowArchiveKeepsThePageForAnotherClose() {
        var session = GuardedSession(withOpenSecondSpace: true);
        var guarded = Identity(session);
        var (app, engine, binding, workspace, window) = PageHost(session, platform: DevicePlatform.Windows);
        using var disposal = app;
        Unlock(app.Send, workspace, guarded.Space);
        var frame = Guid.NewGuid();
        app.Send(new OpenQuickWindowPage(frame, workspace, guarded.Space, window));
        app.Report(engine, new PageCreated(frame));
        app.Send(new Navigate(frame, "https://saved.example/"));
        app.Send(new LockSpace(guarded.Space));

        var close = new ReleaseQuickWindowPage(frame, frame, Archives: true);
        Assert.Equal(new SpaceLocked(guarded.Space), Refusal(app, close));
        Assert.NotNull(app.Pages.Hosted(frame));
        Assert.DoesNotContain(binding.Commands, command => command is ClosePage { PageId: var id } && id == frame);

        Unlock(app.Send, workspace, guarded.Space);
        Assert.Contains(new PageRemoved(frame), app.Send(close));
        Assert.Equal(new ClosePage(frame, KeepsState: false), binding.Commands[^1]);
    }

    [Fact]
    public void NoSpaceTakesAnOfferedPageItMayNotHost() {
        var session = GuardedSession(withOpenSecondSpace: true);
        var locked = Identity(session);
        var open = session["spaces"]![1]!;
        var (app, engine, binding, workspace, window) = PageHost(session);
        using var disposal = app;
        int tabs = app.Workspace(workspace).Current.Spaces.Sum(space => space.Tabs.Count);
        void Refused(PageOffered offer) {
            app.Report(engine, offer);
            Assert.Equal(new RejectOfferedPage(offer.OfferId), binding.Commands[^1]);
            Assert.Empty(app.Drain().OfType<OfferedPageAdopted>());
            Assert.Equal(tabs, app.Workspace(workspace).Current.Spaces.Sum(space => space.Tabs.Count));
        }

        // A locked Space, one of another profile, and a window that is not
        // open or not named take nothing.
        Refused(new PageOffered(Guid.NewGuid(), locked.Profile, null, window, locked.Space, "https://locked.example/", true));
        Refused(new PageOffered(Guid.NewGuid(), ProfileId(open), null, window, locked.Space, "https://other.example/", true));
        Refused(new PageOffered(Guid.NewGuid(), ProfileId(open), null, Guid.NewGuid(), SpaceId(open), "https://closed.example/", true));
        Refused(new PageOffered(Guid.NewGuid(), ProfileId(open), null, WindowId: null, SpaceId(open), "https://nowhere.example/", true));

        // Unlocked, the Space takes it.
        Unlock(app.Send, workspace, locked.Space);
        app.Report(engine, new PageOffered(Guid.NewGuid(), locked.Profile, null, window, locked.Space, "https://unlocked.example/", true));
        Assert.Single(app.Drain().OfType<OfferedPageAdopted>());
        tabs++;

        // A Space being deleted takes nothing.
        app.Send(new BeginDeletingSpace(workspace, window, SpaceId(open), Guid.NewGuid()));
        app.Drain();
        Refused(new PageOffered(Guid.NewGuid(), ProfileId(open), null, window, SpaceId(open), "https://deleting.example/", true));
    }

    /// A Quick Window opens no window of its own, yet a Download that opens
    /// an empty window and then points it at a file, as a sharing site's
    /// does, still downloads: the core holds that window out of sight until
    /// its first navigation decides where it goes.
    [Fact]
    public void AnEmptyWindowAQuickWindowOpensIsHeldUntilItDownloadsOrLoadsInPlace() {
        var session = TwoSpaceSession();
        var (space, profile) = (SpaceId(session["spaces"]![0]!), ProfileId(session["spaces"]![0]!));
        var (app, engine, binding, workspace, window) = PageHost(session);
        using var disposal = app;
        var quick = Guid.NewGuid();
        app.Send(new OpenPage(quick, workspace, space, null, window, TransientPresentation.QuickWindow));
        app.Report(engine, new PageCreated(quick));
        app.Drain();
        Guid Held() {
            var offer = Guid.NewGuid();
            app.Report(engine, new PageOffered(offer, profile, quick, window, SpaceId: null, "about:blank", Foreground: true));
            var changes = app.Drain();
            Assert.Empty(changes.OfType<OfferedWindowAdopted>());
            Assert.Empty(changes.OfType<OfferedPageAdopted>());
            var held = Assert.Single(changes.OfType<OfferedPageHeld>());
            Assert.Equal((quick, workspace), (held.SourcePageId, held.WorkspaceId));
            Assert.Equal(new AdoptOfferedPage(held.PageId, offer, profile, IsPrivate: false, window), binding.Commands[^1]);
            app.Report(engine, new PageCreated(held.PageId));
            app.Drain();
            return held.PageId;
        }

        // Its navigation became a download: the download goes on, and the
        // held page goes without the Quick Window loading anything.
        var downloading = Held();
        app.Report(engine, new EngineDownloadChanged(Transfer(profile, downloading, EngineDownloadState.Downloading)));
        var downloaded = app.Drain();
        Assert.Contains(new TransientPageClosed(downloading, workspace), downloaded);
        Assert.Contains(new PageRemoved(downloading), downloaded);
        Assert.Contains(binding.Commands, command => command is ClosePage { PageId: var id } && id == downloading);
        Assert.DoesNotContain(binding.Commands, command => command is LoadPage { PageId: var id } && id == quick);

        // Its navigation reached a web address: the Quick Window loads it in
        // place, and the held page goes. The empty document it starts on
        // decides nothing.
        var linking = Held();
        const string linked = "https://linked.example/";
        app.Report(engine, new NavigationCommitted(linking, "about:blank", SameDocument: false));
        Assert.NotNull(app.Pages.Hosted(linking));
        app.Report(engine, new NavigationCommitted(linking, linked, SameDocument: false));
        Assert.Contains(new PageRemoved(linking), app.Drain());
        Assert.Contains(new LoadPage(quick, linked), binding.Commands);
        Assert.Null(app.Pages.Hosted(linking));

        // A page still held when its Quick Window goes goes with it.
        var orphaned = Held();
        app.Send(new ReleasePage(quick, KeepsState: false));
        Assert.Null(app.Pages.Hosted(orphaned));

        // iPhone and iPad host no page out of sight, so a Quick Window's
        // page there refuses an empty window and loads nothing.
        var phoneSession = TwoSpaceSession();
        var (phoneSpace, phoneProfile) = (SpaceId(phoneSession["spaces"]![0]!), ProfileId(phoneSession["spaces"]![0]!));
        var (phone, phoneEngine, phoneBinding, phoneWorkspace, phoneWindow) = PageHost(phoneSession, platform: DevicePlatform.Mobile);
        using var phoneDisposal = phone;
        var phoneQuick = Guid.NewGuid();
        phone.Send(new OpenPage(phoneQuick, phoneWorkspace, phoneSpace, null, phoneWindow, TransientPresentation.QuickWindow));
        phone.Report(phoneEngine, new PageCreated(phoneQuick));
        phone.Drain();
        var phoneOffer = Guid.NewGuid();
        phone.Report(phoneEngine, new PageOffered(phoneOffer, phoneProfile, phoneQuick, phoneWindow, SpaceId: null, "about:blank",
            Foreground: true));
        Assert.Equal(new RejectOfferedPage(phoneOffer), phoneBinding.Commands[^1]);
        Assert.Empty(phone.Drain().OfType<OfferedPageHeld>());
    }

    [Fact]
    public void AStagedLinkLoadsOnlyInANewPageOfItsSourcesEngineAndProfile() {
        var session = TwoSpaceSession();
        var (first, second) = (SpaceId(session["spaces"]![0]!), SpaceId(session["spaces"]![1]!));
        var (app, engine, binding, workspace, window) = PageHost(session);
        using var disposal = app;
        var (_, source) = LiveTab(app, engine, workspace, window, first);
        var (peek, elsewhere) = (Guid.NewGuid(), Guid.NewGuid());
        app.Send(new OpenPage(peek, workspace, first, null, window, TransientPresentation.Peek));
        app.Send(new OpenPage(elsewhere, workspace, second, null, window, TransientPresentation.Peek));
        var link = Guid.NewGuid();

        app.Send(new StageLink(peek, source, link, "https://followed.example/"));
        Assert.Equal(new StageNavigation(peek, link, "https://followed.example/"), binding.Commands[^1]);
        Assert.Equal(new StagedLinkElsewhere(elsewhere, source),
            Refusal(app, new StageLink(elsewhere, source, link, "https://followed.example/")));
        var missing = Guid.NewGuid();
        Assert.Equal(new UnknownPage(missing), Refusal(app, new StageLink(missing, source, link, "https://followed.example/")));

        // An engine that creates its page at once, as WebKit does, stages the
        // link in a page that has loaded nothing yet; once the page heads
        // anywhere, it has had its first load.
        app.Report(engine, new PageCreated(peek));
        app.Send(new StageLink(peek, source, link, "https://followed.example/"));
        Assert.Equal(new StageNavigation(peek, link, "https://followed.example/"), binding.Commands[^1]);
        app.Send(new Navigate(peek, "https://followed.example/"));
        Assert.Equal(new StagedLinkElsewhere(peek, source), Refusal(app, new StageLink(peek, source, link, "https://followed.example/")));

        // A link that no longer applies leaves the page where it was.
        app.Drain();
        app.Report(engine, new StagedLinkUnavailable(peek));
        var live = Assert.IsType<PageChanged>(Assert.Single(app.Drain())).Page.Live;
        Assert.Equal((null, false), (live.PendingUrl, live.IsLoading));

        // A link no page loads is forgotten by its source's engine; a source
        // that is gone took its links with it.
        int delivered = binding.Commands.Count;
        app.Send(new DiscardStagedLink(source, link));
        Assert.Equal(new DropStagedLink(link), binding.Commands[^1]);
        app.Send(new DiscardStagedLink(Guid.NewGuid(), link));
        Assert.Equal(delivered + 1, binding.Commands.Count);
    }
}
