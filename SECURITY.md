# Security policy

## Supported versions

PCSearch is under active development. Security fixes are currently tracked on
the default branch and in the newest published release.

## Reporting a vulnerability

Please use GitHub's **Report a vulnerability** action (private security
advisory) when it is available for this repository. If it is unavailable,
open a minimal issue asking for a private contact channel; do not publish
exploit details, credentials, private paths, or user data in a public issue.

Include the affected version/commit, Windows version, reproduction steps, and
the smallest safe proof. We will acknowledge reports, investigate, and publish
a fix or mitigation when appropriate.

PCSearch is local-first: normal operation makes no network requests and the
NTFS journal service exposes no TCP listener. This does not remove the need to
keep Windows, the installer, and model/runtime dependencies up to date.
