# 0009 Messages sent during a run are queued, not refused
Status: accepted
Date: 2026-12-10
Context: `POST /api/rooms/{id}/chat` answered 409 while a run was active and the composer was disabled while
streaming, so the user could not correct or steer the bots mid-run (issue 375). Coding agents such as Claude Code
accept input at any time and deliver it at the next tool boundary; Stop is a separate control.
Decision: the composer stays enabled. A message posted to a room with an active run is stored at once (it shows in
the history), answered with 202 `{queued, messageId}` and held in `InMemoryRunRegistry`. The orchestrator takes it
at the top of each turn and also before it would end the run, adds it to the context and treats it as the last
message (its @mentions pick the next speaker). `replaceActiveRun: true` still cancels the active run.
Consequences: a bot turn already streaming does not see the message until the next turn. The queue lives in
memory and is dropped when the run ends; the stored message stays in the history and a later run reads it as
ordinary history. The 409 busy answer remains only for the race where a run starts between the check and the
registration.
Two ways to send during a run, as in Claude Code: Send (Enter) queues for the next turn as above; Queue for later
(Ctrl/Cmd+Enter, or its button) is held in the browser and sent as a new run when the current one has ended. Held
messages are listed above the composer and can be cancelled; they are lost if the page is reloaded.
Teardown window (issue 377): where the run is about to end, an empty drain marks it closing atomically; from then on it accepts no message, so the endpoint starts a new run for it, which may take over the room without cancelling the closing one. Runs that end for other reasons (Stop, limits, errors) discard what is still queued; the stored message stays in the history and the next run reads it from there.
Unread messages (issue 392): a run that ends without reading what is queued (Stop, approval rejected or expired, limits, errors, replacement) lists those message ids in `unreadQueuedMessageIds` of its `RUN_FINISHED` / `RUN_ERROR` event. The client marks them "Not delivered" with a Send again button instead of treating them as read; the registry keeps the ids until the run's final event has been written, keyed by run id so a run that took over never reports another run's queue.
