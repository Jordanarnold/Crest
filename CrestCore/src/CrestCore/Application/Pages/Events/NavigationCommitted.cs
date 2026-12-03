using CrestCore.Application;

namespace CrestCore.Contracts;

/// A page's navigation took effect at `Url`. A new document begins a record
/// of its own; a move within the document begins one only when it reaches
/// another page, since a fragment is part of the page it names.
public sealed record NavigationCommitted(Guid PageId, string Url, bool SameDocument) : PageEvent(PageId) {
    #region Actions - Pages

    /// A page held out of sight for its first navigation that reaches a web
    /// address goes, and the Quick Window or Peek that opened it loads that
    /// address in place; one still on the empty document stays held.
    internal override void Apply(Pages pages, Page page, PageTurn turn) {
        if (page.HeldOffer is { } held) {
            if (SameDocument || !PageOffered.LoadsInPlace(Url)) return;
            pages.ReleaseHeld(page, turn);
            if (pages.Hosted(held.SourcePageId) is { } source) PageOffered.LoadInSource(pages, source, Url, turn);
            return;
        }
        pages.Update(page, turn.Changes, () => page.Commit(Url, SameDocument));
    }

    #endregion
}
