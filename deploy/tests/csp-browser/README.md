# Isolated CSP browser acceptance

The site CSP allows same-origin scripts and fresh, explicitly opted-in Razor
script nonces. It denies inline event-handler attributes. Only the annotated
Hire endpoint can add the Turnstile origin to script, connection and frame
directives; admin pages never get that permission. Nonce-bearing HTML is not
shared-cacheable. Static font, stylesheet and vendor assets keep the normal
file-serving behavior.

This package does not tighten `style-src`: existing templates and the visual
editor/topology libraries still use inline CSS. Keep the HTML nonce policy stable
at the proxy/CDN; do not independently cache full HTML using an edge rule that
overrides the origin's `no-store`.

On Docker Desktop for Windows with Chrome and Node available, build the
candidate and install the pinned browser driver into a separate temporary folder:

```powershell
docker build -t emecworks-net10-rehearsal:csp-local .
npm install --prefix C:\path\to\disposable-tools --ignore-scripts --no-save --package-lock=false playwright-core@1.61.0
./deploy/tests/csp-browser/Invoke-CspBrowser.ps1 -BrowserTools C:\path\to\disposable-tools
```

The runner uses a temporary internal application/database network, a fixed-target
loopback-only proxy, synthetic credentials/data, and a fresh Chrome profile.
Browser requests outside the fixture are intercepted: the two Turnstile resource
URLs receive local script/frame stand-ins under their original origins, and
all other external requests are aborted. The browser enforces the real application
headers. Neither the real Turnstile provider nor email is used; successful
provider validation remains a future real-provider check.

Coverage includes a fresh matching nonce on each response, absence of inline
event permissions, public search, contact tracking controls, Turnstile frame/script
loading and server rejection of absent proof, admin password sign-in, synthetic
TOTP setup and sign-in, deletion confirmation cancellation, EasyMDE, team inputs,
and dynamic Homelab device/connection controls. No production services are used.
