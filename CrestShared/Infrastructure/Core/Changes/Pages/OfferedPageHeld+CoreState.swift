import Foundation

extension OfferedPageHeld {
    /// A held page arrives through the `PageOpened` before it; the window
    /// that hosts its opener hears of it through `CrestCore.followHeldPages`.
    @MainActor func apply(to state: CoreState) {}

    @MainActor func apply(to core: CrestCore, in batch: inout CoreChangeBatch) {
        apply(to: core.state)
        batch.heldPages.append(self)
    }
}
