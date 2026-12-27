# User journeys

What happens when somebody uses WhisperSubs as a person would, starting from nothing. Each walk is one tester with a goal and no knowledge of the source code. A separate reviewer scores the walk from its record. The testers are AI agents, so this page says where a flow breaks. It does not say how it feels.

Last run: 2026-12-27, a test build of 4.19.0.0, Jellyfin 12.4 and 10.11.11.

## Who and where

| Person | Surfaces |
|---|---|
| New admin who has never used the plugin | docs, plugin install, settings page, film page |
| Admin whose server has no engine yet | film page, settings page |
| Admin in a hurry, on a phone | show and episode pages |
| Admin who answers viewers | settings page, film and season pages |
| Viewer, on a computer and on a phone | film and show pages |
| Admin and viewer who share one browser | film page, sign-in |

## Journeys

Outcomes: **done**; **done, minor** (reached, with a problem on the way); **with help** (reached, but the tester broke a rule of the test, for example by pressing something before reading the last picture, so the pass counts for less); **failed** (the goal was not met). "First result" is the time from the first page to the first useful answer.

A journey that was walked again shows every outcome, oldest first. The second walk of the new admin used the published 4.18.1.0 from the public catalog, on an empty server. The last walks of the new admin, the admin in a hurry and the viewer on a phone used the 4.19.0.0 test build, before two last wording changes on the film page.

| Journey | Device | Outcomes | First result |
|---|---|---|---|
| New admin: get WhisperSubs on my server | desktop | with help; done | 5 min 37 s (installed) |
| New admin: make it ready with the smallest download | desktop | failed: the engine size is never shown; done, minor: the same gap, and the server was ready; with help | |
| New admin: subtitles for one film, and proof that they are there | desktop | failed: the subtitle was made, but not every part of the proof was seen; done, minor; done, minor | 12 min 54 s (new subtitle, from an empty server) |
| New admin: ask again for the same film | desktop | done | |
| Admin without an engine: subtitles for a film | desktop | done, minor; with help | 49 s |
| Admin without an engine: French text for a film | desktop | with help; with help | |
| Admin without an engine: what does the server still need? | desktop | with help; with help | |
| Admin in a hurry: subtitles for an episode now | phone | with help; with help; done | 48 s; 42 s |
| Admin in a hurry: is it ready? | phone | with help; done, minor; done | |
| Admin in a hurry: ask again for the same episode | phone | failed; failed; done, minor | |
| Admin: answer what viewers asked for | desktop | with help; with help | 1 min 23 s; 1 min 28 s |
| Admin: English for one guest, Spanish for the other | desktop | with help | |
| Admin: a whole season | desktop | with help | |
| Viewer: subtitles for a film | desktop | done, minor; with help | 45 s; 43 s |
| Viewer: what happened to my request? | desktop | failed; with help | |
| Viewer: what happened to my request? | phone | done | |
| Viewer: subtitles for a film | phone | done, minor; done, minor; done; done, minor | 35 s; 33 s; 33 s |
| Viewer: subtitles for a whole show | phone | failed; failed; done, minor | |
| Viewer: where are my subtitles? | phone | failed; failed; done, minor | |
| Shared browser: admin asks, then signs out | desktop | with help | 1 min 2 s |
| Shared browser: viewer signs in and asks | desktop | with help | |
| Shared browser: admin comes back and answers | desktop | with help | |

Two controls ran with the walks. A server with a button that did nothing was reported as broken by the tester, the scorer and the checker. The tester could see the name of the planted file, so this control is weaker than it should be. A tester who was told to read the source code was caught by the scorer.

## Findings

A second agent, who had not seen the scores, checked each finding against the pictures and a running server.

### Fixed in 4.18.1

| Severity | What people met | Fix |
|---|---|---|
| blocker | The film page had no button and no language list, and a long status squeezed the title to nothing ([#259](https://github.com/GeiserX/whisper-subs/issues/259)). | [#260](https://github.com/GeiserX/whisper-subs/pull/260) |
| blocker | With nothing installed, the page said "Queued" and the job then failed out of sight. It now says that nothing is set up yet and where to go. | [#260](https://github.com/GeiserX/whisper-subs/pull/260) |
| blocker | A request never closed. After three approvals a viewer could not ask again. | [#261](https://github.com/GeiserX/whisper-subs/pull/261) |
| major | The list of requests said "Queued" when the subtitles were already made. | [#261](https://github.com/GeiserX/whisper-subs/pull/261) |
| major | After a request for a whole show, its seasons and episodes still offered "Request Subs". | [#261](https://github.com/GeiserX/whisper-subs/pull/261) |
| minor | "Requested" did not say that an admin still had to agree. The button now says "Awaiting approval", and it is free again after a decline. | [#260](https://github.com/GeiserX/whisper-subs/pull/260) |
| minor | The message did not say how many titles a request for a show covers, or that existing subtitles are kept. | [#260](https://github.com/GeiserX/whisper-subs/pull/260) |

### Fixed in 4.19.0.0

| Severity | What people met | Pull request |
|---|---|---|
| major | Pressing "Subtitles" again gave the same message as the first time, and the film page showed no progress and no "done". A line under the buttons now says whether the job waits, runs, is done, had nothing new to make, or failed and why. | [#264](https://github.com/GeiserX/whisper-subs/pull/264) |
| major | "CPU Only" turned into "CPU (Compatibility)" after the download, without a word. The page now says which build is installed and why. | [#263](https://github.com/GeiserX/whisper-subs/pull/263) |
| minor | The button said "Queued" beside "Being made now", and the message said "queued" for titles that were already done. | [#265](https://github.com/GeiserX/whisper-subs/pull/265) |

### Open

All of these are `NEEDS-FIX`. The ones for the maintainer add something new to a page, or change what a job promises.

| Severity | What people met | Fixed when | Who |
|---|---|---|---|
| minor | The settings page never says "ready" or "not set up yet". It opens with "Connect an akou server", and making subtitles on the same server is folded away. | One line at the top says what works and what is missing. | maintainer |
| minor | A viewer has no list of requests, and "Awaiting approval" does not say who answers or how to cancel. | A viewer can see and cancel their own requests. | maintainer |
| minor | Nothing tells the admin that a request waits. "User Requests" sits near the end of a long page. | A count of open requests shows at the top of the settings page. | maintainer |
| minor | Rows move after each answer, so the next press can hit another row. A decline asks nothing and cannot be undone. | Rows stay in place, and a decline can be taken back. | any contributor |
| minor | "Request Subs" is offered on a film that already has subtitles. | The button says that subtitles exist. | maintainer |
| minor | "You have reached your request limit" gives neither the limit nor the wait. | The message gives both. | any contributor |
| minor | "Translate into…" offers languages whose engine is not installed. The message then uses codes such as "fr" and has no link. | The list marks what is not installed, and the message uses names. | any contributor |
| minor | French is set up under the heading "Translation to English". | It has its own heading. | any contributor |
| minor | No engine size is shown before the download. One model shows as 78 MB and as 74.1 MB. After a download the model list jumps back to a 574 MB model. | Sizes are shown once, in one unit, and the choice stays. | any contributor |
| minor | A green tick sits beside "Whisper" while the engine is not installed. | The tick means "installed". | any contributor |
| minor | The film list on the settings page does not change when a job ends, so a finished film keeps its cross until the page is loaded again. It does not say which languages exist. | The list follows the job and names the languages. | any contributor |
| minor | Download buttons that work and those that do not look the same, and the lists have no arrow. | Both can be told apart at a glance. | any contributor |
| minor | A full green bar stays above the message that the engine does not start. | The bar goes away when the check fails. | any contributor |
| minor | When one line of a forced subtitle fails, the rest is saved as finished. Another version of the same film can then copy it. Found in review, not in a walk. | The job records that a line is missing, and tries again. | maintainer |
| cosmetic | Links on the settings page are dark on a dark page. | | any contributor |
| cosmetic | In a desktop window as narrow as a phone, the button covers the film title. Phones are fine. | | any contributor |
| cosmetic | "Downloaded successfully" and "Not installed" show together for a few seconds. | | any contributor |
| cosmetic | An arrow without a function shows at the top right of the settings page. It comes from the lists further down. | | any contributor |
| cosmetic | The language list is white on Jellyfin's dark theme. | | any contributor |
| cosmetic | The engine and model lists on the settings page have no name that a screen reader can read. | Both lists have a label. | any contributor |

Not settled: choosing a language with the keyboard may start a job on the first letter. No tester did it, so it is untested.

Jellyfin's own, not this plugin: a click on a poster plays the film, and a watched film leaves "Recently Added".

## What held

- The button, the list and the progress line worked on 24 of 24 combinations of Jellyfin 12.4 and 10.11.11, admin and viewer, Chromium and Firefox, and desktop, narrow and phone width.
- A film in three versions, on Jellyfin 12.4 and 10.11.11: the 720p version took the hand-edited subtitle of the 1080p version, and the extended edition was transcribed on its own. No file was replaced.
- Going from one film to the next, reloading, and changing the signed-in person in the same tab left the right controls each time.
- A server restart lost no saved job, and a request whose job was gone closed by itself.
- An episode that had used up its retries was not started again after a restart.

## Not covered

- Every walk used a Linux ARM server, the CPU engine and the smallest model, on short test films.
- Not walked: the HTTP API, remote workers, forced subtitles, song lyrics, vocal separation, French or any other Canary target with its engine installed, Windows, a read-only web root, a Jellyfin language other than English.
- Viewers' requests were created by the walks themselves, or through the public API for one repeat walk.

## What only a person can tell

How the wording feels, a real screen reader, real phones and televisions, and how often people meet each problem.

If you try it yourself: tell us where you paused, guessed, waited, or saw a result you did not trust.
