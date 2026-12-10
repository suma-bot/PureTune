# Native WPF offline window checks

Run after the shared main project has been integrated and built:

```powershell
pwsh -File tests/WindowChecks/Run.ps1
```

For a different integrated build output:

```powershell
pwsh -File tests/WindowChecks/Run.ps1 -AppOutput 'C:\absolute\integrated-output'
```

This project references the built `PureTune.dll` directly. It does not build the main project or touch its shared `obj`. The runner builds only `tests/WindowChecks`, then starts two separate STA processes (`seed`, `restart`) sharing one fresh random profile under `artifacts/ui-review/run-*/Profile`. `PURETUNE_DATA_DIR` is set before constructing `App` or touching application static paths. All API clients receive `HttpMessageHandler` fixtures; every fallback HTTP client uses an unreachable loopback proxy. The QQ cookie is an arbitrary offline marker. No real credentials or sessions are read.

The harness loads the real application resources, constructs the real `MainWindow`, and renders real WPF controls. It invokes WPF automation peers for buttons, routed events for context-menu items and album text, and drives actual modal `LibraryDialog` controls. Only test-owned application windows are opened off-screen. Screenshots render each window directly with `RenderTargetBitmap` at 192 DPI (2x); desktop pixels and other windows are never captured. The player is muted with volume zero, and fixture playback URLs contain no audio.

The seed process checks empty-state controls, name validation, playlist creation, three NetEase and three QQ songs added through rendered row menus, source labels, song selection, destructive-dialog cancellation, and QQ album navigation while NetEase is active. Real NetEase and QQ row-play buttons use their respective URL handlers, return legal empty-URL/copyright refusals, keep the browsing source unchanged, and produce no audio; QQ requests include the synthetic QQ authentication envelope and never fall back to NetEase. The restart process verifies persisted songs and identities, signed-out cloud state, fake QR failure and overlay dismissal, a complete synthetic QR success through the real login overlay, cloud root pagination/deduplication/upload IDs, cancelled cloud deletion, dark minimum-size layout, forbidden/network error UI and refresh recovery, and a deliberately late cloud response after logout. Final page screenshots wait for the actual transient toast to expire.

Each run produces assertion JSON, console logs, a summary, application screenshots, and separate dialog screenshots. `artifacts/ui-review/latest-run.txt` points to the most recent output. Any failed assertion or dispatcher exception produces a nonzero exit status. Unknown API paths are reported as failed fixture coverage.
