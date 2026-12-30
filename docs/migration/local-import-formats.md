# Local import formats

Status: source-backed routes as of 2026-09-26. Build, native, data, and rollback behavior on final desktop, iOS, and Android packages still needs validation. These imports add local Tapal data; they do not modify the original files or provider mailboxes.

| Route shown in Tapal | Source accepted | Current scope |
| --- | --- | --- |
| Import EML | Local `.eml` files | Imports supported mail into a local Imported Mail account. |
| Import MBOX | Local MBOX files with an explicit framing policy | Imports supported mail locally. Framing ambiguity holds the remaining source for review. |
| Import Contacts | Local `.vcf` or `.vcard` files | Imports supported fields into local Contacts. |
| Import Apple Mail | A local Apple Mail library | Imports selected `.emlx` mail and supported local rules and signatures. Account settings and Envelope Index are excluded. |
| Import Thunderbird | A local Thunderbird profile | Imports supported Berkeley/Thunderbird maildir-style stores, contacts and filters. This is a profile route, not a general standalone maildir importer. |
| Import ICS | Local `.ics` calendar files in Calendar | Imports supported events into local Calendar. This is separate from the five mail/contact import-run kinds. |

Tapal has **no dedicated Gmail Takeout or Outlook PST importer**. If a Takeout export provides an MBOX file, the user can extract it and choose Import MBOX, but this route does not map Takeout labels or reproduce a Gmail account. A PST file is not accepted by any current import route. Standalone maildir, device-to-device transfer, and full application-account migration also need their own reviewed paths; a Thunderbird profile's maildir-style store does not establish those capabilities.

The current controls are under Settings > Support > Import Mail, with the ICS route in Calendar. Existing [Apple Mail](apple-mail.md) and [Thunderbird](thunderbird.md) notes describe their narrower source-backed behavior. Do not treat these source descriptions as final platform or data-integrity certification.
