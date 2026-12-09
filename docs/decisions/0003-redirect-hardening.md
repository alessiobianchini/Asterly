# 0003 Outbound HTTP refuses unsafe redirects
Status: accepted
Date: 2026-12-09
Context: provider and inference clients followed redirects, which allows SSRF and credential leaks across hosts.
Decision: no automatic redirects on named clients; `SafeEndpointClient` for plugin providers (#260), model discovery
(#255) and `EndpointRedirectPolicy` on the inference path (#263) replay only same-origin or https-upgrade hops and refuse
private, loopback and other-origin hops. Refusals are logged without the target address (#266, #269). Shipped in 1.17.8
and 1.17.9.
Consequences: an endpoint that legitimately redirects to another origin fails. Look for "Refused a redirect" in api.log.
