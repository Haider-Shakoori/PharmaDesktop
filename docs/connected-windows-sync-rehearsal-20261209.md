# Connected Windows v2 sync transport rehearsal

Backend pin: Pharmacy cd9dc5a4351abd805566d6c62e867558ed4eab9f, dedicated v2 routes are disabled by default.

The proof-verified connected login now carries activation identity. A separate online transport binds the exact session, checks expiry, uses fixed v2 status/scope/pull/push routes, requires a revision, rejects mismatched tenant/actor pushes, and validates scope identity and branch/location membership. No fallback to v1 or offline authorization. Synthetic HTTP fixtures exercise routing, scope identity, revision and expiry.

This is a transport component, not a WPF login/session-store replacement. Existing legacy and standalone mode remain unchanged. Production enablement, connected WPF composition, trusted offline branch grants, native purchasing/adjusted-sale compatibility, physical device and LAN tests, and release packaging remain gated. CI must pass at the exact head.

First desktop CI 48255155535: compilation stopped at CS9007 in the synthetic test JSON; production sources compiled. Corrected fixture literal and async assertions, added push routing/actor fixture, and bounded scope response read time. Backend timestamp correction pin: 22362754947893f378b0486876e77505fde508d6. Exact-head CI pending.

WPF connected-login preview now uses the same certificate-pinned loopback fixture for v2 status/scope/read-only branch pull. Signed login is followed by scope discovery; exactly one assignment auto-selects, multiple assignments require selection. No operational database, legacy host, offline grant or write request is opened by this preview. Session is cleared on new activation/login, authorization error, and close. EN/FA/PS controls provided. Production dashboard and durable local write composition remain deliberately gated; exact preview build and practical test required. Desktop b909e879 CI passed; backend 2236275 functional suite passed with 572 tests and two formatting-only issues corrected in 8fbdafb97eff070919f3044f8250b47a3566d9d0.
