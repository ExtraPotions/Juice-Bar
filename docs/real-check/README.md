# Real check

Things to try in the real app and on the real project page before calling a visible change done. Tests use stand-ins; this list is for the real thing.

## Start

- **The real thing:** the release `JuiceBar.exe` from GitHub Releases, and the GitHub project page.
- **Right build:** the **About** tab shows the version. Or compare the exe's SHA256 with the release's `JuiceBar.exe.sha256`.
- **Apart from the owner's copy:** only one Juice Bar runs at a time. To try another build, back up `%APPDATA%\JuiceBar\settings.json`, close the running copy (**Exit**, or `WM_CLOSE` to the `JuiceBarController` window), and start the test copy through Explorer. Afterwards close it, restore the settings file byte for byte and start the installed copy again.
- **Close:** **Exit** in the settings panel or the flyout.

## Never

- Never test in the copy the owner is using, and never take their mouse, keyboard or focus without asking first.
- Never post `--list` output, `settings.json` or `juicebar.log` anywhere: they hold device names and addresses.
- Never write real device names, addresses, serial numbers, accounts or machine paths in this folder. They go in `local.md` beside it, which Git ignores.

## Table

| Feature | Last tried | Build | Where | Result |
| --- | --- | --- | --- | --- |
| [About and updates](about-and-updates.md) | not tried yet | | | only the owner can try it for now |
| [Project page](project-page.md) | 2026-12-29 | 1.11.2 (`e2798d0`) | github.com, desktop browser, signed in | works: steps 1–5 seen; the signed-out view was not opened |
