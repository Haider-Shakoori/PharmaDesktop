# Connected Windows v2 sync transport rehearsal

Backend pin: Pharmacy cd9dc5a4351abd805566d6c62e867558ed4eab9f, dedicated v2 routes are disabled by default.

The proof-verified connected login now carries activation identity. A separate online transport binds the exact session, checks expiry, uses fixed v2 status/scope/pull/push routes, requires a revision, rejects mismatched tenant/actor pushes, and validates scope identity and branch/location membership. No fallback to v1 or offline authorization. Synthetic HTTP fixtures exercise routing, scope identity, revision and expiry.

This is a transport component, not a WPF login/session-store replacement. Existing legacy and standalone mode remain unchanged. Production enablement, connected WPF composition, trusted offline branch grants, native purchasing/adjusted-sale compatibility, physical device and LAN tests, and release packaging remain gated. CI must pass at the exact head.

First desktop CI 48255155535: compilation stopped at CS9007 in the synthetic test JSON; production sources compiled. Corrected fixture literal and async assertions, added push routing/actor fixture, and bounded scope response read time. Backend timestamp correction pin: 22362754947893f378b0486876e77505fde508d6. Exact-head CI pending.
