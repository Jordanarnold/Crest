using CrestCore.Application;

namespace CrestCore.Contracts;

/// A download the engine runs, which the core records in its download ledger.
public abstract record EngineDownloadEvent(EngineDownload Download) : EngineEvent {
    #region Abstract Methods

    /// Applies what `engine` reported about the download to the ledger,
    /// publishing what it changed and handing the engine commands it causes
    /// to the turn.
    internal abstract void Apply(EngineDownloads engineDownloads, Engine engine, EngineDownloadTurn turn);

    #endregion

    #region Actions - Routing

    /// A page held out of sight whose first navigation became this download
    /// has nothing left to show, so it goes while the download goes on.
    internal sealed override void Route(CrestApp app, Engine engine, ChangeFeed changes) {
        app.EngineDownloads.Report(this, engine, new EngineDownloadTurn(changes, app.Issue, app.Clock.Now));
        app.Pages.ReleaseHeldDownload(Download.SourcePageId, new PageTurn(changes, app.Issue, app.ClosePreparations));
    }

    #endregion
}
