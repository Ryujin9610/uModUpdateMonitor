# uMod Update Monitor

A uMod/Oxide plugin that checks installed plugins against uMod metadata, reports version and file hash status, and supports manual downloads for detected updates.

**Warning:** This project was made with AI assistance. Review and verify the code before use.

## Installation

1. Copy `uModUpdateMonitor.cs` to your server's `oxide/plugins` directory.
2. Reload the plugin. It creates or updates its config at `oxide/config/uModUpdateMonitor.json`.
3. Grant trusted administrators the `umodupdatemonitor.admin` permission. Built-in server admins can also use its commands.

## Commands

- `/umodupdates check` — check installed plugins.
- `/umodupdates list` — show the latest check results.
- `/umodupdates download <plugin>` — download one detected update.
- `/umodupdates download all` — begin bulk download; confirm with `/umodupdates download all confirm`.

Commands are available in chat and the server console. Downloads are written to `oxide/plugins` with a backup of an existing file.

## Checks and safety

The config controls automatic checks, startup checks, request spacing and timeout, rate limit cooldown, retry count and delay, maximum download size, hash verification, and manual download behavior. The checker honors HTTP `Retry-After` responses. File verification is read-only and does not replace plugin files.

## License

This project is licensed under the MIT License. See the [LICENSE](LICENSE) file for details.
