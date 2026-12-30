Not tried yet: written from the code. Only the owner can try this for now, because it needs the mouse on the live taskbar.

# About and updates

**What it does:** the About tab shows the installed version. **Check for updates** asks GitHub for the latest release, **Update** downloads it, checks its SHA256 and restarts into it, and **Release notes** opens the release page.

**Ways in:** right-click the taskbar strip (or the tray icon, when it is on), then the **About** tab.

**Try it:**

1. Open **About**. The version matches the release you installed.
2. With the latest release installed, click **Check for updates**. The button shows `Checking…`, then `Up to date`.
3. With the previous release in place, click **Check for updates**. It shows `Version x.y.z available` and an **Update to x.y.z** button.
4. Click **Update to x.y.z**. Juice Bar closes and comes back within a few seconds, **About** shows the new version, and no `JuiceBar.new.exe` or `JuiceBar.old.exe` is left next to the exe after that restart.
5. With the network off, click **Check for updates**. It shows `Couldn't reach GitHub`, and the strip keeps showing levels.
6. Click **Release notes**. The browser opens that version's release page.

**Stand-ins:** the unit tests `Updater: …` run on made-up redirects and files. `JUICEBAR_LIVE_TESTS=1` adds two tests against the real release page. Neither has been compared with the real button yet.

**Traps:**

- Up to 1.11.2 the check used GitHub's API, which allows 60 anonymous requests an hour per IP address, shared by every device on the connection. When they were used up, step 2 showed `Couldn't check for updates`. From 1.11.3 the check reads the release page's redirect, which has no such limit.
