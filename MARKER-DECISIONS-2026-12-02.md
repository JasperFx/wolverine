# JEREMY marker decisions, 2026-12-02

Jeremy reviewed markers one at a time, then said: "Keep it as written to all issues now. I'm going to have to follow up with deeper edits later."

**Rule for every remaining marker:** KEEP the drafted text as written and remove the marker. A draft inside the comment (`Draft: "..."`) becomes a plain paragraph; a marker that only labels a section a session wrote is deleted, leaving the section as is. EXCEPTIONS: (1) a marker that flags a stale FACT (a version, a count, a behaviour that has since changed) gets the fact corrected from the current code or release, then the marker removed; (2) a marker that says to recheck something when critterstack ships stays. Decision markers ("your call", "choices to check") are accepted as the code currently does them.

## critterstack docs/guide/event-model.md
- line 84 (Importing a board, why the import lives in critterstack): KEEP the draft as written (remove the marker, keep the paragraph).
- line 216 (end of model import, what comes after the loop): KEEP the draft as written.
- line 221 (A plan from the model, why a plan comes from the model): KEEP the draft as written.
- line 260 (Slices only the code derives, why left out): KEEP the draft as written.
- line 345 (end of A plan from the model, what comes next): KEEP the draft as written.

## critterstack docs/guide/lead-work-queue.md
- line 211 (Supervising with the event stream, why one stream): KEEP the draft as written.
- line 245 (after the events table, where it sits against merging): KEEP the draft as written.

## critterstack docs/reference/events.md
- line 3 (page opening, what the stream is for): KEEP the draft as written.

## wolverine docs/tutorials/event-modeling.md
- line 39 (Pieces table, critterstack row): KEEP the marker until critterstack 0.5.0 ships (recheck then).
- line 266 (Rules and Questions, Bobcat half): FACT: Bobcat 1.2.3 shipped #575 and #870. Replace "once a Bobcat release after 1.2.2 carries that half. Until then, write the rules and questions in the definition yourself." with wording that says Bobcat 1.2.3 and later do this (drop the "until then" clause), and remove the marker.
- line 435 (.Inferred(), Bobcat half): FACT: same, Bobcat 1.2.3. "Once a Bobcat release after 1.2.2 carries it, the import writes" becomes "From Bobcat 1.2.3, the import writes"; remove the marker.
- line 536 (#6077 sentence): CONFIRMED, already says Pending (Jeremy's 12/2 rule: Pending = the spec itself isn't done). Remove the marker, keep the sentence.
- line 851 (ports) and line 868 (critterstack commands and links): KEEP the markers until critterstack 0.5.0 ships.
- line 245 (Rules and Questions section): KEEP as written; remove the marker.
- line 312 (What It Reads, and What Goes Back Out): KEEP as written; remove the marker; ADD a short factual note after the table that both event-model exports take `--out <file>` to write only the export to a file (wolverine#6084), linking to Exporting the Event Model.
- line 416 (Marking a Guess with .Inferred()): KEEP as written; remove the marker.
- SWEEP (not a marker): point stale `bobcat import-event-model` mentions in the tutorial at `critterstack import-event-model`; keep links to Bobcat docs where they are about the Bobcat.EventModel library or its callout codes.
- line 513 (write-specs inferred-hint notices + bobcat vocabulary tip): KEEP as written; remove the marker.
- line 715 (scaffold inferred-hint notices): KEEP as written; remove the marker.
- SWEEP (not a marker): since #6087 (rc.4) scaffold writes a Human-triggered command as the HTTP endpoint write-specs posts to (a handler only with TriggerKind.MessageHandler or no Wolverine.HTTP). Fix any tutorial text that says a Human command becomes a message handler or tells the reader to edit Human to Http during review.
- line 724 (Pending Specifications for Declared Slices), line 778 (describe-event-model --specs), line 908 (the recap): KEEP as written; remove the markers.
