# RoundSoundMimic — Enhancement Ideas

A living list of ideas for improving the remote-control player. Nothing here is
committed to a release promise. Items that shipped were moved to **Deployed
already**; obsolete ideas (seek slider, tray menu, session picker) were removed.

## Playback

- **Pause/resume drift check** — on resume, compare local extrapolation against
  a server position fetch every N seconds to correct drift (e.g., after a
  system sleep).
- **Artwork cache keyed by `BuildArtworkKey`** — a repeated full refresh for the same
  item (e.g. the manual fetch that is replayed after a refresh that was already in
  flight) currently downloads and decodes the cover again; a keyed cache would make
  the repeat free.

## Reliability / maintainability

- **Fetch telemetry** — log fetch cadence (count per minute, failure rate) to a
  rolling debug file to validate that the polling reduction works as intended.
- **Single DispatcherTimer audit** — ViewModel owns the playback timer and
  MainWindow owns the vinyl/EQ timers; document which timer owns which concern to
  avoid regressions.

## Deployed already

- 1-second session probe against the Jellyfin sessions endpoint (a LAN server
  is cheap to query). The earlier network-free local position extrapolation was
  reverted in favour of reading the position directly from the server.
- The seek bar was removed to keep the layout compact. Elapsed/total time is
  available from the progress-ring tooltip, and the ring's band is hoverable.
- Empty playback shows an idle message and dims the transport controls.
- Queue popup: lists the session queue, highlights the current track, centers it
  when the popup opens, and jumps playback when a row is clicked. Handles both
  `PlayState.NowPlayingQueue` and the session-root queue used by Jellyfin Media
  Player.
- Transport tooltips on Prev, Play/Pause, Next, Favorite, and Queue.
- Keyboard shortcuts: Space = play/pause, Left = previous, Right = next,
  F = favorite. Ignored while the config/queue popup or a text box has focus;
  Escape closes the queue popup.
- Transcoding badge: reads `TranscodingInfo.TranscodeReasons` from the active
  session and shows `TRANSCODING TO <codec>` with a reason tooltip. Hidden when
  the track is direct-played.
- Manual commands (Prev/PlayPause/Next) force an immediate fetch and bypass the
  6 s "waiting for update" grace window.
- Vinyl/EQ rendering extracted from MainWindow into `Services/VinylVisualizer`.
- Vinyl spin is advanced by a code-behind `DispatcherTimer` (a `Stopwatch` supplies
  the delta) instead of a controllable `RepeatBehavior="Forever"` Storyboard, which
  stopped looping after a `Pause`/`Resume` and left the cover frozen while music kept
  playing. The angle freezes on pause and resumes from the same position.
- The 1-second probe re-reads the play state (`PlayState.IsPaused`) alongside the
  position. Previously the flag was only read by a full refresh, so the value latched
  by the refresh that follows a `NextTrack` command — taken in the window before the
  client reports the new item as playing — stuck until the item changed again, leaving
  the Play/Pause icon on Play and the vinyl frozen while the progress bar kept moving.
  A missing session no longer forces "playing", and the spin timer re-reads
  `IsPlaying` as a safety net against a missed notification.
- The transport UI is published straight from the session snapshot, before the
  artwork download and the user-data round trip: the ring, icon and vinyl spin
  update as soon as the server reports the new track instead of after the cover
  arrives (measured with a simulated 800 ms cover download: ring at 0.5 ms instead
  of ~810 ms).
- The 1-second probe no longer returns early while a full refresh is in flight, so
  the play state keeps converging during a slow cover download. Session snapshots are
  timestamped and an older one can no longer overwrite the value a newer one applied
  (a full refresh keeps working for a second or more after reading its snapshot).
- The post-command refresh peeks immediately, waits up to 4 s for the client to
  report the change, and only treats a flipped paused flag as "the command landed"
  for PlayPause. For Next/Prev a flip is not evidence — clients briefly report the
  outgoing track as paused while loading the next one — and treating it as such made
  the widget refresh the OLD track and then wait for the next probe. Each transport
  command now logs its detect/refresh timings to the debug log so a slow catch-up can
  be attributed to the client or to us.
- The system-volume read (NAudio/COM endpoint enumeration) runs on a worker thread
  and no longer blocks the UI thread at the top of every full refresh.
