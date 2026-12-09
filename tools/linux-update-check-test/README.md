# Linux update metadata check

Linux x64 checks once after startup and can also check on demand. The client
sends an anonymous GET to `/api/update/linux-x64`; offline test hosts never make
this request. When a newer release is available, the user may choose
a folder and explicitly download it. The download uses a separate anonymous
client without redirects, checks its size and SHA-256, and atomically publishes
only a package matching the server's checksum. It never overwrites an existing file or installs the
package. A missing endpoint, unavailable channel, malformed metadata or network
error is shown as unknown, not as an up-to-date result. Windows update metadata
is deliberately unrelated.

Metadata is limited to 16 KiB even for a response without Content-Length and
the 10-second deadline includes the complete response body. Duplicate JSON
field names are refused. Caller cancellation still propagates to the caller.
The hash and the package are obtained through the same service infrastructure;
this is an integrity check, not an independently authenticated release signature.

The server enables this separate channel only when its existing
`system_settings` contains all three values:

- `latest_linux_app_version`: three numeric version components;
- `latest_linux_app_download_url`: the HTTPS URL on `pit.pitcrewdrive.nl`,
  `/downloads/PitCrew-<version>-linux-x64.tar.gz`;
- `latest_linux_app_sha256`: the 64-digit SHA-256 of that exact package.

Setting those values and distributing an actual verified package are separate
release operations; this code does neither. A valid response is compared with
the installed assembly version. The fixture uses only a fake HTTP handler and
synthetic package bytes; it performs no real download.
