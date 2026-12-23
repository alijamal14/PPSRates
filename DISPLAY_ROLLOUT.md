# Paired TV rollout

The administration UI and display live in the sibling pakistancurrency repository. The API, schema and authorization live here. Deploy the additive migration first. No branch should lose its current pricing scope during a release.

## Preparation

1. Export the current CRM GET /api/crm/live-display response and authenticated GET /PPS/EZForex/rates/api/display-settings/all response from the corresponding applications into private storage. Back up SQL display.Settings, audit.ChangeLog and the CRM settings. Keep these exports out of Git.
2. In pakistancurrency run `node scripts/reconcile-display.mjs crm.json sql.json` with Node 22.18 or newer. The report includes additions, differing values, unchanged scopes, the original SQL ETag and a proposed global request. SQL wins conflicts, including explicit false, null and empty lists. Exit code 2 means the UI would normalize some values. Resolve those before publishing. This command makes no network requests and writes no database rows.
3. In staging apply sql/migrations/008_tv_health.sql after 001–007 and deploy the API and web app together. Verify the read and write logins have the existing auth schema grants. Keep PUBLIC_RATES_CUTOVER unset for the first web build. Old display editors must be refreshed before creating new overrides because writes require revision preconditions.
4. Compare the proposed request with the current SQL settings. Publish the approved changes through Display Studio or its authenticated PUT /PPS/EZForex/rates/api/display-settings endpoint with CSRF and the report's If-Match. Reconcile again if the stored version changed. Never silently overwrite a newer revision. Leave existing scoped fields explicit until a manager chooses Inherit.

## TV kiosk browser setup

- Run the TV browser on a persistent, dedicated profile. Do not use incognito, guest mode, or a profile that is wiped on reboot or by a cleanup tool. Chrome compiles GPU pipelines the first time each globe and rate-change effect appears and caches them in the profile. In 4K tests on 17 December 2026, a fresh profile had stalls of up to 167 ms that faded over about a minute. A reused profile held about 59 FPS from the start, with the worst frame at 50 ms.
- Keep hardware acceleration enabled, and check that `chrome://gpu` reports GPU compositing and rasterization as hardware accelerated.
- After each install or browser update, let the board run for a few minutes, including some rate changes, before it is shown to customers. The daily restart in the pilot must reuse the same profile.

## Acceptance

- Compare all three profiles at 720p, 1366 × 768, 1080p and 4K. Include long text, precision, tick changes, full-screen controls, QR scan time and device loss. Verify prices against the same SSE tick. Chart values cover the visible PKR sample window. Original-market open and range use FX labels.
- Test concurrent edits, replacement of ordered lists, a zone override, a location override, restoration, and a parent edit. Scope rules apply on both reads and writes. A device ignores submitted scope IDs.
- Test pairing and revocation on a pilot TV. Verify the version, heartbeat and applied revision in TV Devices. Stream counts are notifications only. Allow one minute for confirmation. Effective revisions track the newest SQL row version across the three layers. Do not use an effective ETag to edit a different raw scope.
- Disconnect SSE, HTTP and network separately. Verify masking immediately on disconnect, no cross-device cache use, recovery and a clean cold launch. Check technical support contacts and controlled temporary reveal. A revoked session must leave the board.
- Capture performance traces on representative hardware. Run a 72-hour pilot measuring memory, frame intervals, connection recovery, daily restart and config changes. Do not assume a desktop preview represents branch hardware.

## Cutover and rollback

After every branch has paired and passed the pilot, build the web app with PUBLIC_RATES_CUTOVER=true. This serves the authorized shell at both /live-display and /PPS/EZForex/rates/tv, keeps the old installed app URL and manifest identity, redirects CRM management to Rates Admin and closes the old CRM settings API. Check installed app updates, the SW, cached links and the production authentication deadline. The configured default enforcement deadline is 2027-01-15 00:00 UTC. Keep the protection in place.

Use the scope's revision history for configuration rollback. For an application regression restore the prior compatible authorized frontend and backend together, retaining schema additions and audit records. Never bypass enforced pairing to restore a screen. Confirm current authorization and live prices again after recovery.

## Local verification on 17 December 2026

The built Astro preview ran in isolated headless Chrome on a GTX 1080 using ANGLE D3D11 at 3840 × 2160 and device scale factor 1. After six seconds of warmup, each 30-second sample used simulated rising quotes every two seconds and four visible columns. Frame counts use requestAnimationFrame timestamps, not hardware presentation counters.

| Layout | Callbacks/s | p95 interval | Worst interval | Layout shift events |
| --- | ---: | ---: | ---: | ---: |
| 24-inch compact | 58.04 | 16.9 ms | 216.8 ms | 0 |
| Standard with globe | 38.80 | 33.3 ms | 433.3 ms | 0 |

The standard globe did not meet the 50–60 FPS goal. Development builds also varied, particularly on the globe layout. The earlier live benchmark used a different workload and browser presentation mode. Do not claim a production speedup based on these figures.

To reproduce, serve the built assets locally, open /PPS/EZForex/rates/preview and send a same-window message in the preview console. This uses simulated data. Do not run it on an operational TV.

    window.postMessage({
      type: 'display-draft', scenario: 'Rising',
      config: {
        displayProfile: 'standard', sideVisualMode: 'globe',
        columnsByProfile: Object.fromEntries(['compact24','standard'].map(k =>
          [k,['openDay','dayRange','localTime'].map(key=>({key,visible:false}))]))
      }
    },location.origin)

Repeat with displayProfile set to compact24. Record the frame interval distribution and the layout-shift performance entries after warmup. Confirm the simulator watermark and live changes before measuring. Repeat on branch hardware with an authorized staging account, the real feed cadence and a GPU trace before sign-off.


## Rates Admin access control rollout

Apply `sql/migrations/009_access.sql` after 008 before deploying the matching API. Test first against a staging copy. The frontend and backend live in separate repositories. Ship the matching builds together. Back up the database and record the existing active SuperAdmin by LoginGUID. Never rerun the bootstrap migration to recover access.

1. Confirm the existing SuperAdmin can sign in with the same authenticator. Test a second session. Verify that attempts to disable or demote the only active administrator fail.
2. Open `/PPS/EZForex/rates/admin#access`. Built-in roles retain their existing meaning. A custom role adds independent permissions. Start restricted users with BranchStaff and no other scope, then assign custom roles to explicit targets. Removing a custom assignment does not remove any built-in access.
3. Assign global pricing read and zone-only pricing write to a test account. Verify the second zone is read-only. Pair a test TV against a configured branch, zone and type. Check that the association stays unchanged. Verify a second branch using the same zone cannot be managed with a branch-only assignment.
4. Check display draft-only, announcement-only, publish and restore separately. Test removing inherited fields, concurrent saves and restoring a stale version. Verify a password reset preserves the recipient's authenticator, invalidates old sessions and does not change the operator's session. Check the activity log.
5. After pricing acceptance, set `LiveDisplay__DisableLegacyPricingKey=true` on the API and build the web application with `PUBLIC_RATES_PRICING_CUTOVER=true`. Confirm the old pricing API rejects writes. Preserve the encryption key configuration used by TOTP. Do not rotate or remove it as part of this change.
6. Keep `PUBLIC_RATES_CUTOVER` independent. Follow the paired TV pilot above. Check all four appearance modes on the staff portal, verify the TV retains its own colors and test signing out with an unsaved draft.

Rollback must preserve the protected API boundary. Retain the additive schema and audit data, and block legacy pricing writes at the edge if reverting the API to a version that lacks the new switch. Recheck assigned access and invalidate affected sessions before resuming operations.
