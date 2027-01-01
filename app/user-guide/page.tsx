import './user-guide.css';
import {GuideReturnLink} from '../components/GuideReturnLink';
/* eslint-disable @next/next/no-img-element -- The small static logo must remain compatible with the portable Vite build. */

const formats = [
  ['General System Access Request', 'Last_First_(ORG)_GEN_SAAR_DDMMMYYYY'],
  ['Privileged System Access Request', 'Last_First_(ORG)_PRIV_TYPE_SAAR_DDMMMYYYY'],
  ['DoD Cyber Awareness', 'Last_First_(ORG)_DoD_Cyber_Cert_DDMMMYYYY'],
  ['User Agreement', 'Last_First_(ORG)_User_Agreement_DDMMMYYYY'],
  ['8140 Certification Memo', 'Last_First_(ORG)_8140_Cert_Memo_DDMMMYYYY'],
  ['Privileged User Training', 'Last_First_(ORG)_Privileged_User_Training_Cert_DDMMMYYYY'],
  ['DTA Training', 'Last_First_(ORG)_DTA_Training_DDMMMYYYY']
];

export default function Guide() {
  return (
    <main className="guide">
      <GuideReturnLink appName="R.A.P.T.O.R." />
      <header>
        <div className="guide-brand">
          <img src="/raptor-icon.png" alt="R.A.P.T.O.R. raptor claw and verified document logo" />
          <div>
            <p>Reference</p>
            <h1>R.A.P.T.O.R. User Guide</h1>
            <p>Role-Based Access Personnel Tracking &amp; Oversight - RockNet</p>
          </div>
        </div>
      </header>
      <nav>
        {[
          'Getting Started',
          'Systems',
          'Users',
          'Evidence',
          'Sync & Backup',
          'Reconciliation & Exceptions',
          'Exports & Notifications',
          'Archive'
        ].map(item => (
          <a key={item} href={`#${item.toLowerCase().split(' ')[0]}`}>
            {item}
          </a>
        ))}
      </nav>
      <aside>
        <ul>
          <li>Use this guide for routine operation, evidence handling, reporting, and recovery.</li>
          <li>Each signed release also includes a one-page Executive Capability Summary.</li>
        </ul>
      </aside>

      <section id="getting">
        <h2>1. Getting Started</h2>
        <ol>
          <li>
            Launch R.A.P.T.O.R. If your verified Windows ID has no saved name, enter your full name when prompted.
          </li>
          <li>
            Choose <b>Read-Only Access</b> or <b>Full Access</b>.
          </li>
          <li>
            Choose <b>Map System Folder</b> to open the system folder, or use <b>User Administration → Set Up System</b>{' '}
            the first time.
          </li>
          <li>For Full Access, wait until it opens. The checks made first are described under Access Modes below.</li>
          <li>
            Choose <b>Sync</b>, then select Daily Sync or Legacy Import and the required scope.
          </li>
          <li>Review proposed record changes, conflicts, REWORK items, and cleanup actions.</li>
          <li>
            Apply verified updates, then choose <b>Commit Session</b> to save local changes to the system folder.
          </li>
          <li>
            Choose <b>Log Off</b> when finished so pending work completes and Full Access is released.
          </li>
        </ol>
        <h3>Access Modes</h3>
        <ul>
          <li>
            <b>Read-Only:</b> Review, search, and filter, and view the audit log and export its receipt, without
            changing records or evidence. To export the directory, run reports, or change records, switch to Full
            Access.
          </li>
          <li>
            <b>Full Access:</b> Opens after the first storage checks pass. Only one operator can hold Full Access at a
            time.
          </li>
          <li>
            When Full Access opens at start-up or with <b>Switch to Full Access</b>, R.A.P.T.O.R. first checks the lock,
            the checksum of the records file, and the audit-log entries added since this computer&apos;s last check. The
            records sections, the backup, and, when it is due, the audit history are checked in the background while you
            work. The status line shows <b>Checking Storage…</b> until those checks finish. <b>Commit Session</b> waits
            for them, and a <b>Full Rescan</b> can start only after they pass. A Sync without Full Rescan can run at
            once, and your saves go to the local copy as usual. Any other action that changes records or documents in
            the system folder at once is refused until the checks pass, with a message that says what to do. The first
            start on a computer, a start after another computer made changes, and a start after a problem can take
            longer, because more is checked before Full Access opens. <b>Map System Folder</b>, reconnecting, and
            restoring a backup check everything first.
          </li>
          <li>
            If a background check finds a problem, a red <b>Start-up Check</b> notice says what was found, usually
            within a minute after it is found; while Sync or Commit Session runs, it shows after they finish. The
            session stays open, your saves keep going to the local copy, and a Sync without Full Rescan can still run,
            but <b>Commit Session</b>, <b>Full Rescan</b> and any other action that changes records or documents in the
            system folder at once are refused, except a restore. Choose <b>Verify Storage</b> to run the complete check
            again. If it passes, the notice closes and you can commit. If it fails, choose <b>Log Off</b>; your changes
            stay in the local copy, and if the check also fails at the next Full Access start, R.A.P.T.O.R. opens
            Read-Only and shows the recovery choices. After <b>Switch to Read-Only Access</b>, the status line keeps
            saying what was found.
          </li>
          <li>
            Read-Only Access is identified by a persistent amber banner and frame. Choose <b>Switch to Full Access</b>{' '}
            in the banner to make changes.
          </li>
          <li>
            Keyboard users can press Tab once after the page loads and choose <b>Skip to User Directory</b>. Windows
            open on their first control, Esc closes them, and focus returns to where you were. Screens that must be
            answered, such as Choose Your Access, Previous Application Logon, and the session lock, ignore Esc and keep
            Tab inside until you choose an option.
          </li>
          <li>Multiple Read-Only operators may connect; only one Full Access operator may edit at a time.</li>
          <li>
            Saves, including documents you add to a user, go to the local copy on your computer without checking the
            system folder. Every two minutes, R.A.P.T.O.R. checks in the background that you still hold Full Access. If
            it was lost (for example, another session took Full Access), a red <b>Full Access Lost</b> notice shows when
            and why, usually within about three minutes; while Sync or Commit Session runs, it shows after they finish.
            Your saves keep going to the local copy, but <b>Commit Session</b> and other changes to the system folder
            are refused. Choose <b>Log Off</b>; your changes stay in the local copy. When Full Access is free, open the
            information system with Full Access again on the same computer: R.A.P.T.O.R. brings your saved changes
            forward before editing opens and stops for review if the same record was changed in both places. A network
            hiccup during the check does not count as a loss.
          </li>
          <li>
            If Full Access is in use by another operator, R.A.P.T.O.R. identifies the current editor by full name,
            Windows ID, workstation, and session start time.
          </li>
          <li>
            Open <b>User Administration → Operator Directory</b> to view names and Windows IDs recorded in the selected
            system&apos;s verified audit history.
          </li>
        </ul>
        <h3>Dashboard Navigation and Status</h3>
        <ul>
          <li>Routine actions remain in the header: Map, Sync, Clean Up, Commit Session, and Log Off.</li>
          <li>
            Other actions are grouped under <b>User Administration</b>, <b>Reports &amp; Oversight</b>, and{' '}
            <b>System Tools</b>.
          </li>
          <li>
            Only one menu stays open; choosing an option, opening another menu, pressing Escape, or moving focus away
            closes it.
          </li>
          <li>
            <b>Local Changes</b> shows whether work is clean, pending, committing, or needs recovery.
          </li>
          <li>
            <b>Recent Activity</b> shows the last five completed or failed actions for the session.
          </li>
          <li>
            Processing panels show the stage, current item, count, percent, and two timers: <b>Current Process</b> and{' '}
            <b>Total Processing Time</b>.
          </li>
          <li>
            Current Process restarts at each new stage. Total Processing Time keeps counting from the start of the
            action until it completes or stops with an error.
          </li>
          <li>Notifications are nonblocking; expand one to read or copy the full detail.</li>
        </ul>
        <h3>Compliance Trend</h3>
        <ul>
          <li>
            The <b>Compliance Trend</b> chart under the summary tiles shows the percentage of active users who were
            compliant each week.
          </li>
          <li>
            Choose <b>3</b>, <b>6</b>, <b>9</b>, or <b>12 Months</b>. The chart covers exactly the users the User
            Directory filters show; disabled and In Progress users are never counted.
          </li>
          <li>
            Point at the chart, or select it and press the left and right arrow keys, to read any week.{' '}
            <b>Show the Numbers</b> lists the same values as a table.
          </li>
          <li>
            Select <b>Hide Chart</b> to collapse the chart to its headline, and <b>Show Chart</b> to bring it back. The
            choice is remembered on this computer.
          </li>
          <li>
            The history is recorded, not estimated. Recording happens during Full Access sessions, starting with the
            first one on this version. Dates before that have no line.
          </li>
          <li>
            No history is recorded for an In Progress user (an account still being created through an open SAAR
            request).
          </li>
          <li>An Organization Status File carries today&apos;s status only, so its chart has no history.</li>
        </ul>
        <h3>Color Scheme</h3>
        <ul>
          <li>
            Choose <b>Color Scheme</b> under <b>System Tools</b> to change the colors of headers, buttons, and
            highlights. It is available in Read-Only and Full Access.
          </li>
          <li>
            Pick one of the listed schemes or a custom color. Red and amber mean problems and warnings, so a red or
            amber custom color is moved to the nearest other color. The choice applies at once and is remembered on this
            computer for your Windows account.
          </li>
          <li>
            Red and amber keep their meaning (problems and warnings) in every scheme. The default is Official Navy; the
            earlier forest green is still available as R.A.P.T.O.R. Green. <b>Restore Default Colors</b> returns to the
            default. Dark Mode is set separately.
          </li>
        </ul>
      </section>

      <section id="systems">
        <h2>2. The Information System</h2>
        <ul>
          <li>
            R.A.P.T.O.R. tracks one information system. Set it up once with <b>User Administration → Set Up System</b>{' '}
            (name, type, and organization); afterward, <b>Edit System</b> changes those details and its time zone.
          </li>
          <li>
            Mapping remembers the path for the signed-in Windows user and loads the existing system manifest. A computer
            keeps one mapped system, and a computer that had several mapped keeps the one used last.
          </li>
          <li>
            In Full Access, <b>Map System Folder</b> reopens only the current system&apos;s folder; a folder that
            belongs to another system is refused and nothing changes. To work on a different system, choose{' '}
            <b>User Administration → Edit System → Use a Different System Folder</b>: pending changes are committed
            first, then the other system replaces this one on this computer. In Read-Only, mapping another system&apos;s
            folder asks before opening it.
          </li>
          <li>Remap only when the system folder path changes or becomes unavailable.</li>
          <li>
            The system has a <b>Time Zone</b>. Full Access asks for it the first time the system is opened without one;
            change it later with <b>Edit System</b>. Until it is set, each computer uses its own time zone.
          </li>
        </ul>
        <h3>Organization Folders</h3>
        <ul>
          <li>
            Mapping prepares a top-level <code>Organizations</code> folder.
          </li>
          <li>
            Use <b>Manage Organizations</b> to create each organization beneath it.
          </li>
          <li>The Information System Organization description does not create an evidence folder.</li>
          <li>
            Each document folder starts with the organization name, such as <code>LM SAAR</code> or{' '}
            <code>LM DoD Cyber Cert</code>.
          </li>
          <li>
            Place new files in the organization root. A file that needs correction stays there too, with{' '}
            <code>REWORK_</code> added to the start of its filename, for example{' '}
            <code>REWORK_Doe_Jane_(ORG)_SAAR_01JAN2026.pdf</code>. A PDF on the system folder that is marked REWORK gets
            that name at the next Commit.
          </li>
          <li>
            Fix the file and its name in place. You may keep the <code>REWORK_</code> prefix: every Sync rechecks REWORK
            files, and once the rest of the name passes every storage rule, Sync removes the prefix and files the
            document normally. While the old file still has the name without the prefix and moves at the next Commit,
            the prefix stays until a Sync after that Commit. When the old file is a ZIP that still waits to move, and
            the corrected copy goes to the folder it is in or moves to, the corrected copy is stored with{' '}
            <code>_CONFLICT_</code> and a short code at the end of its name, and the record follows it.
          </li>
          <li>
            Rework folders are no longer created or scanned. Files already in an existing Rework folder are left alone;
            move them to the organization folder by hand when you are ready to correct them.
          </li>
        </ul>
        <h3>Organization Contacts</h3>
        <ul>
          <li>
            Choose <b>Organization Contacts</b> at the top of the User Directory, or under <b>User Administration</b>,
            to open the contacts directly. Read-Only sessions can view them and select an email address or phone number,
            but cannot change them.
          </li>
          <li>
            Choose <b>Add Contact</b> to record who to contact for an organization. Contacts are also shown at the
            bottom of <b>Manage Organizations</b>.
          </li>
          <li>
            Choose a position: <b>Program Manager</b>, <b>CPSO/FSO/GSSO</b>, <b>ISSM</b>, <b>ISSO</b>,{' '}
            <b>System Administrator</b>, <b>Distro List</b>, or <b>GRP Email</b>. Choose <b>Other</b> to enter a
            position of your own; it is then offered for every organization in this system.
          </li>
          <li>
            Record an organization&apos;s distribution list or group mailbox as a contact with the position{' '}
            <b>Distro List</b> or <b>GRP Email</b>, so SAAR drafts can be addressed to it. These contacts, and those
            with a custom position that names a shared mailbox (such as Distribution List or Group Mailbox), are not
            offered for <b>CC</b> on an email about one user.
          </li>
          <li>
            Enter the contact&apos;s name, then choose <b>Email</b> or <b>Phone</b> and enter the address or number. Use{' '}
            <b>Add Email or Phone</b> for up to four entries per contact.
          </li>
          <li>
            A User Record opens with <b>What to Do Next</b>: each missing, overdue, or soon-due item and what to do
            about it, or that nothing is needed and when the next item is due. It names the button the record shows,{' '}
            <b>Prepare Outlook Draft</b> or <b>Prepare Organization Notice</b>, and does not suggest a draft when every
            open item is under an active exception.
          </li>
          <li>
            For an <b>In Progress</b> user (an account still being created through an open SAAR request), the record
            shows an <b>In Progress</b> pill. <b>What to Do Next</b> starts with who the request waits on and leaves the
            SAAR out of the items and the draft, so you can collect the other documents meanwhile. If the user&apos;s
            organization is emailed as a group, no draft is offered, because organization notices leave In Progress
            users out. <b>Account Changes</b> shows <b>Open SAAR Requests</b> in place of <b>Disable User</b>, and{' '}
            <b>Delete User</b> is not available while the request is open. In <b>Edit User Information</b>, the name,
            Middle Initial, Official Email, and Organization are locked because the open request uses them; Affiliated
            Organization(s) can still be edited.
          </li>
          <li>
            A User Record shows the contacts for that user&apos;s Organization, so you can email or call them while
            working the record.
          </li>
          <li>
            When you prepare a follow-up email from a User Record, check <b>CC</b> next to each contact you want copied.
            Each checked contact&apos;s first email address goes on the CC line; contacts without an email address are
            not listed, and the user is never copied on their own email. Up to 20 contacts can be copied, and the audit
            record names them by position and name.
          </li>
          <li>
            Contacts can be edited or removed at any time. Remove takes effect at once; select Undo in the message that
            follows to put the contact back. Undo is offered until the next contact change, Add Contact, or Edit, or
            until the window closes. Positions are not required, so an organization without a contact is not flagged.
          </li>
          <li>
            Contacts are saved in the system&apos;s records, included in each Commit and in backups, and every addition,
            change, or removal is recorded in the audit log by name and position when you Commit.
          </li>
          <li>
            Contacts need records format version 8. After anyone saves a system with this version, operators on older
            R.A.P.T.O.R. releases must update before they can open that system.
          </li>
        </ul>
        <h3>Direct User Email</h3>
        <ul>
          <li>
            Some organizations ask that their users not be emailed directly about account documents. In{' '}
            <b>Organization Contacts</b>, find the organization under <b>Direct User Email</b>, choose{' '}
            <b>Stop Direct Email</b>, and enter one to four group email addresses. Only Full Access can change this, and
            every change is recorded in the audit log when you Commit.
          </li>
          <li>
            <b>Contact Users</b> leaves that organization&apos;s users out of the BCC batches, and{' '}
            <b>Contact Organizations</b> shows <b>Prepare Notice</b> for the organization instead. A User Record for one
            of its users shows <b>Prepare Organization Notice</b> in place of <b>Prepare Outlook Draft</b>.
          </li>
          <li>
            A notice from <b>Contact Organizations</b> lists only the status and document type selected there. Check{' '}
            <b>Include All Overdue and Missing Documents</b> to have each organization&apos;s notice list every overdue
            or missing document for each of its users instead. Overdue or missing documents under an active exception
            are left out, and the notice says so.
          </li>
          <li>
            Either one stores an <b>Organization Notice</b> PDF, copied to the system&apos;s Reports folder at the next
            Commit, records its SHA-256 in the audit log, and opens one Outlook draft to the group email with the PDF, a
            compliance spreadsheet of the same users, and any applicable templates attached. Each listed user&apos;s
            history records the notice as sent through the organization&apos;s group email. Nothing is sent until you
            send the draft.
          </li>
          <li>
            <b>Share with Organizations</b> emails the organization&apos;s Compliance Snapshot, spreadsheet, and status
            file to its group email instead of its ISSM and ISSO, and a single status file fills in the group email.
            <b>Email All Active Users</b> leaves the organization&apos;s users out and adds its group email once. For a
            SAAR request, the requester&apos;s draft suggests the group email.
          </li>
          <li>
            <b>Check Outlook</b> accepts files from the group email, but only files named for that organization. A file
            from the group email named for another organization is held in <b>Needs Attention</b>.
          </li>
          <li>
            Choose <b>Email Users Directly</b> to go back to emailing each user. The setting needs records format
            version 12; operators on R.A.P.T.O.R. 1.5 or earlier must update before they can open a system saved with
            it.
          </li>
        </ul>
      </section>

      <section id="users">
        <h2>3. Add and Update Users</h2>
        <h3>Roles and Requirements</h3>
        <ul>
          <li>
            User roles are <b>General</b> and <b>Privileged</b>.
          </li>
          <li>DTA and S-DTA are Privileged User Types, not separate roles.</li>
          <li>All users require a SAAR, DoD Cyber Cert, and User Agreement.</li>
          <li>Privileged users require Privileged User Training.</li>
          <li>Privileged types other than DTA and S-DTA require an 8140 Certification Memo.</li>
          <li>
            Users whose only types are DTA or S-DTA require DTA Training and show 8140 Memo as N/A. SDTA and S_DTA are
            read as S-DTA.
          </li>
          <li>
            <b>DTA Training is recorded by completion date, not by file.</b> On the User Record, enter the date the user
            completed it and choose <b>Record DTA Training Date</b>. The newest date makes it Current for one year. Each
            entry is audited with who recorded it. DTA Training files are still filed by Sync but do not count; when one
            is on record, the card offers its filename date as a starting point. Notices ask the user to reply with
            their completion date instead of sending a certificate.
          </li>
          <li>
            SAAR status is <b>Present</b> or <b>Missing</b>; SAARs never expire.
          </li>
          <li>Annual evidence becomes Due Within 30 Days, then Overdue, and remains Overdue until replaced.</li>
          <li>
            Evidence is due one year after its filename date and shows <b>Due Today</b> on that date. It becomes Overdue
            at midnight in the system&apos;s time zone, so every operator sees the same day counts.
          </li>
          <li>A temporary exception applies through the end of its expiration date in the system&apos;s time zone.</li>
        </ul>
        <h3>Add a User</h3>
        <ol>
          <li>
            Choose <b>Add User</b> in the User Directory.
          </li>
          <li>
            Drag in a completed SAAR or choose <b>Browse Files</b>.
          </li>
          <li>Review the detected name, Organization, Official Email, role, and Privileged User Type.</li>
          <li>Add available supporting evidence as a PDF or a ZIP containing exactly one PDF.</li>
          <li>
            If supporting evidence is unavailable, document the missing items and continue; each item remains marked
            Missing.
          </li>
          <li>The SAAR cannot be omitted during manual user creation.</li>
          <li>Submit the record; accepted PDFs are compressed and stored in the correct organization folder.</li>
        </ol>
        <h3>SAAR Data Recovery</h3>
        <ul>
          <li>Filename identity and organization take priority.</li>
          <li>Supported fillable DD2875 or derived-SAAR fields provide fallback identity and organization.</li>
          <li>
            Official Email comes from the labeled form field or the first valid address after the Official Email label.
          </li>
          <li>Manual Add User permits a valid email entry when the form email is missing.</li>
          <li>Image-only scanned or unreadable SAARs cannot create users automatically.</li>
          <li>Designation of Person maps Military to MIL, Civilian to CIV, and Contractor to CTR.</li>
        </ul>
        <h3>SAAR Requests</h3>
        <p>
          User Administration &gt; <b>SAAR Requests</b> tracks each DD 2875 from the first signature until it is filed.
          Full Access starts, sends and closes requests; Read-Only Access sees the status only. Signers sign in their
          own PDF reader with their CAC; R.A.P.T.O.R. never signs. Each request shows the signature it waits on and its{' '}
          <b>Days at Stage</b>. <b>Follow Up</b> appears once an email for that signature has had no reply for three
          days. When another organization creates the account, the request waits for that organization to return the
          completed SAAR.
        </p>
        <p>
          With Full Access, choose a person&apos;s name to open that request beside the list: who it is for, what it
          waits on, one button for the next step, and every copy and email in time order. <b>Back to Overview</b>{' '}
          returns to the overview, which shows how many requests wait on each signature, the account creation drafts and{' '}
          <b>Check Filed SAARs</b>.
        </p>
        <p>
          Read-Only Access shows status only: one line with how many open requests are at each stage, and a table of
          each person&apos;s Organization, status and <b>Days at Stage</b>. <b>Show closed and cancelled</b> adds the
          requests that have ended.
        </p>
        <p>
          Beside each SAAR <b>To</b> or <b>Account Creator Email</b> field, <b>Organization contacts</b> lists that
          organization&apos;s group emails, distribution lists and other contacts with an email address; choosing one
          fills in the field, which you can still edit. The list is not shown for an organization with no contact email
          addresses or group emails.
        </p>
        <ol>
          <li>
            <b>Set up the form once per system.</b> In System Tools &gt; <b>DD 2875 Form</b>, choose{' '}
            <b>Add Blank DD 2875</b>, pick your organization&apos;s blank DD 2875, and match each signature field to its
            stage. A system can keep more than one form, for example the current revision and the one being phased out:
            add each blank, give it a label, and use <b>Make Default</b> on the one new requests should attach.
            Returned, received and filed SAARs on any stored form are recognized and read with that form&apos;s fields,
            so keep the old form stored while old-format requests are still coming in. <b>Replace</b> on a form fixes
            its file or fields; copies already added keep the stages recorded for them. Until a form is set up, SAAR
            Requests can start requests but cannot read signed SAARs or draft any SAAR email.
          </li>
          <li>
            <b>Start a request.</b> Choose <b>Start SAAR Request</b>, pick the person&apos;s <b>User Record</b> (or{' '}
            <b>New person (no user record yet)</b>), and say who creates the account. For a delegated organization, the{' '}
            <b>Account Creator Email</b> is where its Part IV email goes. A new request waits on the requester&apos;s
            signature. For a new person, R.A.P.T.O.R. adds an <b>In Progress</b> user record in the same save, so
            documents the person sends meanwhile (for example the DoD Cyber Cert and User Agreement) are filed on that
            record. If the Official Email belongs to an Active user, the request is for that user. If an Active record
            with the same name and organization has no Official Email, <b>Start Request</b> says so and becomes{' '}
            <b>Use This Record and Start</b>, which gives that record the email and makes it In Progress. A Disabled or
            In Progress record for the person, or an Active record with the same name and organization and another
            email, stops the start with the reason. An open request for a new person started before In Progress records
            existed shows <b>Create In Progress User</b> or <b>Use This Record</b> when you open it, to link it once.
          </li>
          <li>
            <b>Start requests from signed SAARs.</b> For SAARs that reached you signed with no request in R.A.P.T.O.R.,
            choose <b>Start from Signed SAARs</b> and pick one or more PDFs. With several, a review table shows one row
            per SAAR: check the organization, MIL/CIV/CTR, access, and who creates the account (set it for every row at
            once if they match), then start them. Each start adds the person&apos;s In Progress user record as above.
            Repeats, people who already have an open request, files the start check refuses (including an Active record
            with no Official Email, which only a single start can use), and unreadable files are left out with the
            reason.
          </li>
          <li>
            <b>Email each signer.</b> A request that needs an email shows a <b>Draft Email</b> button named for the
            signature it asks for, such as <b>Draft Email for Supervisor / Sponsor signature</b>. It queues an Outlook
            draft with the form attached; review and send it from Outlook. Once an email has gone out, the next step is{' '}
            <b>Add Signed Copy</b>, and after three days without a reply it is <b>Draft Follow-up</b>. To email another
            signature than the one the request waits on, use <b>Email a different signature</b>.
          </li>
          <li>
            <b>Send for account creation.</b> Once every approval is signed, <b>Ready for Account Creation</b> groups
            the requests by who creates the account: your System Administrator contact, or the delegated
            organization&apos;s <b>Account Creator Email</b>. Each group is one Outlook draft with its SAARs attached,
            up to 25 SAARs or about 20 MB per draft so the message stays sendable; a larger group gets more than one
            draft. Choose <b>Draft Email</b> beside the group in the overview, or the same draft from any of its
            requests, then review and send it from Outlook. Changing its <b>To</b> changes it for every SAAR in that
            draft.
          </li>
          <li>
            <b>Follow up.</b> When no completed SAAR has come back for three days since the last email,{' '}
            <b>Account Creation Follow-ups</b> offers one follow-up draft per address, listing when each SAAR was first
            sent.
          </li>
          <li>
            <b>Add the signed copies.</b> Choose <b>Add Signed Copies</b> and pick every signed PDF that came back for
            an open request, up to 50 at a time. Each goes to the open request with the same official email on the form;
            the result lists each file under <b>Each file</b>, with the reason for any that could not be matched. To add
            one copy to a particular request, use <b>Add Signed Copy</b> on that request. SAARs that Sync files for the
            person, including copies from Outlook, are linked automatically, or with <b>Check Filed SAARs</b>.
          </li>
          <li>
            <b>File and close.</b> When a request shows <b>Ready to close out</b>, choose <b>File on User Record</b>, or{' '}
            <b>Add User and File SAAR</b> for a request with no user record. It opens the user record, including an In
            Progress one (or Add User), with the SAAR already chosen; saving returns to SAAR Requests and closes the
            request. <b>Close Out</b> closes a request whose SAAR was filed another way. Closing makes an In Progress
            user Active: compliance and compliance history start then (a record linked with <b>Use This Record</b>{' '}
            existed before the request, so its history continues). Once a request is closed or cancelled, the copies
            RAPTOR kept while it was in progress are removed from <code>System\SAAR In Progress</code> by the next
            Commit after it ends (copies added in the last hour wait for a later Commit); the filed SAAR is the record.{' '}
            <b>Cancel Request</b>, at the bottom of a request, asks for a reason first; a cancelled request cannot be
            reopened.
          </li>
          <li>
            <b>Cancel with an In Progress user record.</b> A record linked with <b>Use This Record</b> existed before
            the request: cancelling returns it to Active with the blank Official Email it had before, and nothing is
            removed, disabled or archived. An In Progress user record the request created with no documents is removed
            with the request. One that holds documents offers <b>Keep as Disabled</b> (the default: the record is
            disabled and its documents move to the organization Archive at the next Commit),{' '}
            <b>Delete the user record</b> (as Delete User does, after the same confirmation; reversal requires a
            verified backup), or <b>Keep it and start a new request</b> (a new request for the same person waits on the
            requester&apos;s signature).
          </li>
          <li>
            <b>Where copies wait.</b> Each copy you add or start a request from is kept in your local copy, so adding
            it, reading it and attaching it to a draft do not use the system folder. The next Commit copies the copies
            of open requests to <code>System\SAAR In Progress</code>; until then Read-Only users and other computers see
            the copies from the last Commit. Copies of a request that starts and ends before you commit are never copied
            there. If the system folder already holds a different copy under the same name that the committed records
            name, the Commit stops before saving the records and the copy is listed in the Recovery Center; cancelling
            the request and starting it again lets the other changes commit. A copy the records name that is in neither
            your local copy nor the system folder, such as one set aside because it changed after it was added, stops
            the Commit the same way until the original file is put back or the request is cancelled. After you reopen
            the system, a local copy that differs from the copy another computer committed under the same name is set
            aside in the local copy&apos;s <code>System\SAAR In Progress Quarantine</code>, listed in the Recovery
            Center and never used.
          </li>
        </ol>
        <h3>Privileged Accounts</h3>
        <ul>
          <li>
            Use <code>username_type</code>, such as <code>jsmith_dev</code> or <code>jsmith_dta</code>.
          </li>
          <li>Separate multiple privileged accounts with commas.</li>
          <li>
            Types are case-insensitive and stored consistently, so <code>_DEV</code> and <code>_dev</code> are the same.
          </li>
          <li>A verified PRIV SAAR may elevate the role even when supporting evidence is missing.</li>
          <li>Missing supporting evidence remains visible and notification-ready.</li>
        </ul>
        <h3>Edit, Disable, Re-Enable, or Delete</h3>
        <ul>
          <li>
            Open a User Record and choose <b>Edit User Information</b> to correct name, organization, middle initial, or
            Official Email.
          </li>
          <li>
            When <b>Save User Information</b> or <b>Submit</b> stores the update, the User Record closes and a
            notification confirms the save. If the update cannot be stored, the record stays open with your entries.
            After <b>Save User Information</b>, the record also stays open when files, an exception, or an access change
            are still waiting in it, so nothing you picked is dropped.
          </li>
          <li>
            <b>Changes save right away; files move at the next Commit.</b> Editing, disabling, re-enabling, deleting a
            user, and moving evidence from one user to another save the record locally at once. The file renames and
            moves they need are queued and run at the next Commit (or at logoff), before the records are saved to the
            system folder, so you do not wait on it while you work. When R.A.P.T.O.R. is opened from its Windows
            launcher, a Full Rescan runs the queue first as well, so that its scan takes those renames and moves into
            account; the files themselves still move on the system folder at the next Commit.
          </li>
          <li>
            Queued moves follow the record as it stands when the queue is run: at commit, or at the start of such a Full
            Rescan. If you disable a user and re-enable them before that, nothing is archived.
          </li>
          <li>
            Name or organization corrections rename available evidence at commit without overwriting collisions,
            including associated Archive evidence and files in an existing Rework folder, which stay in the same storage
            category.
          </li>
          <li>
            If an individual file is stale, unavailable, or slow, its existing association remains with the corrected
            user and the file is listed for later Reconciliation. The user correction is not reversed.
          </li>
          <li>
            A pre-existing duplicate identity or Official Email is flagged for Reconciliation but does not block an
            operator from correcting the User Record.
          </li>
          <li>Disable normally requires an updated SAAR; a documented justification may override the upload.</li>
          <li>
            Disabling preserves supporting-document status. Its evidence moves to the organization Archive at the next
            Commit.
          </li>
          <li>A newer active SAAR may propose a re-enable, but an operator must approve it.</li>
          <li>
            Manual re-enable brings the newest disabled SAAR back to the active SAAR folder at the next Commit when no
            replacement SAAR is supplied.
          </li>
          <li>
            Deleting a user requires a written justification and confirmation. The record is removed right away; its
            evidence is found and archived at the next Commit.
          </li>
          <li>
            Sync never disables an In Progress user because of a DISABLED SAAR; only Close Out or cancelling the SAAR
            request ends In Progress.
          </li>
          <li>
            At commit, a file that is already missing is logged and skipped. A file that cannot be moved for another
            reason (for example, the system folder is busy) stays queued and is tried again the next time the queue is
            run; the commit summary lists it as a warning, and a Full Rescan started from the Windows launcher says how
            many requests stayed queued.
          </li>
        </ul>
        <h3>User Directory</h3>
        <ul>
          <li>
            Search by name, email, Organization, Affiliated Organization, contractor, privileged account, or type.
          </li>
          <li>
            Filter by organization, affiliated organization, status, role, privileged type, email, SAAR, document, and
            compliance. Search, compliance, status, and Organization are always shown; choose <b>More Filters</b> for
            the rest. More Filters stays open while one of its filters is set, so no filter is ever hidden while it
            narrows the list.
          </li>
          <li>
            Choose a <b>Quick View</b> for common questions: <b>Not Compliant</b>, <b>Only Under Exception</b>,{' '}
            <b>Overdue</b>, <b>Due Within 30 Days</b>, <b>Missing Items</b>, <b>SAAR Missing</b>, or{' '}
            <b>Official Email Missing</b>. A quick view clears the other filters first. <b>Overdue</b>,{' '}
            <b>Due Within 30 Days</b>, and <b>Missing Items</b> also set User Status to <b>Active Users Only</b>, so
            they list the same users as the dashboard tiles of the same name. Choosing one of those tiles does the same.
          </li>
          <li>
            Select <b>SAAR Missing</b> to isolate records without a SAAR. An In Progress user is never SAAR Missing;
            choose <b>SAAR In Progress</b> to list In Progress users who have no current SAAR yet.
          </li>
          <li>
            An <b>In Progress</b> user is a person whose account is still being created through an open SAAR request.
            The row shows an <b>In Progress</b> tag, and the SAAR cell reads <i>In Progress – waiting on</i> the next
            stage (for example <i>In Progress – waiting on Supervisor / Sponsor</i>) or{' '}
            <i>In Progress – ready to close out</i>, and <i>Present (awaiting Close Out)</i> once a current SAAR is
            filed. Their other documents show as for any user.
          </li>
          <li>
            The User Status filter (under More Filters) starts at <b>Active and In Progress</b>. Choose{' '}
            <b>Active Users Only</b> to leave In Progress users out, <b>In Progress Users</b> to list only them,{' '}
            <b>Disabled Users</b>, or <b>All Users</b>.
          </li>
          <li>
            The <b>Active Users</b> tile excludes Disabled and In Progress users. The <b>In Progress Users</b> tile
            beside it counts accounts still being created through an open SAAR request and lists them in the directory.
            The Compliant, Not Compliant, Due, Overdue, and Missing tiles do not count In Progress users.
          </li>
          <li>The Privileged User Type filter and column hide when General is selected.</li>
          <li>
            The <b>Compliance</b> column shows <b>Compliant</b>, <b>Not Compliant</b>, <b>In Progress</b>, or{' '}
            <b>Disabled</b> for each user. In Progress is neither Compliant nor Not Compliant. Use the compliance filter
            to show only one, or choose the <b>Compliant Users</b> or <b>Not Compliant Users</b> tile on the dashboard.
            The column, filter, tiles, and CSV export all use the same rule.
          </li>
          <li>
            A Not Compliant user whose every missing or overdue item is under an active exception shows{' '}
            <i>Only under exception</i> under the badge. They are still Not Compliant. The compliance filter choice{' '}
            <b>Not Compliant (Only Under Exception)</b> shows only them, and the <b>Not Compliant Users</b> tile adds a
            second line, <i>N only under exception</i>, that applies that filter. The totals do not change.
          </li>
          <li>
            Use <b>Reset Filters</b> to restore the defaults.
          </li>
          <li>Choose 20, 40, 50, or 100 rows per page from the controls above or below the table.</li>
        </ul>
      </section>

      <section id="evidence">
        <h2>4. Filename Rules</h2>
        <ul>
          <li>
            Use <b>Last Name</b>, then <b>First Name</b>, then organization, document type, and date.
          </li>
          <li>
            The required stored date format is <b>DDMMMYYYY</b>, such as <b>24AUG2026</b>.
          </li>
          <li>Matching is case-insensitive.</li>
          <li>
            Sync tolerates underscores, commas, ordinary spaces, and extra separators when the meaning is unambiguous.
          </li>
          <li>
            Document type is read from the filename itself; folder names, user names, and organization names do not
            determine the type.
          </li>
          <li>
            Recognized complete calendar, month-name, and Julian day dates are normalized to DDMMMYYYY. Time-only and
            incomplete dates are not accepted as evidence dates.
          </li>
          <li>
            Calendar formats include{' '}
            <b>YYMMDD, MMDDYY, DDMMYY, YYYYMMDD, MMDDYYYY, DDMMYYYY, YYYY-MM-DD, and YYYYMMDDZ</b>.
          </li>
          <li>
            Month-name formats include <b>YYMMMDD, DDMMMYY, MMMDDYY, YYYYMMMDD, DDMMMYYYY, and MMMDDYYYY</b>.
          </li>
          <li>
            Julian day formats include <b>YYDDD, DDDYY, YYYYDDD, and DDDYYYY</b> when the orientation is unambiguous.
          </li>
          <li>
            Safe filename separators include underscores, hyphens, periods, commas, and spaces. A slash is not accepted
            because Windows treats it as a path separator.
          </li>
          <li>
            Common month variations and mistakes—such as SEPT, FEBUARY, AGUST, SEPTMBER, OCTBER, NOVEMEBER, and
            DECEMEBER—are recognized only when they form a valid date.
          </li>
          <li>
            Short numeric and Julian dates are used only when they can mean just one date; otherwise the file keeps its
            REWORK_ prefix for operator correction.
          </li>
          <li>The immediate organization folder is authoritative and replaces an incorrect filename organization.</li>
          <li>A file goes into a document folder only after its whole name passes every naming rule.</li>
        </ul>
        <div className="formats">
          {formats.map(([label, format]) => (
            <div key={label}>
              <span>{label}</span>
              <code>{format}</code>
            </div>
          ))}
        </div>
        <h3>Accepted Evidence</h3>
        <ul>
          <li>Accepted formats are PDF and ZIP containing exactly one PDF.</li>
          <li>Direct PDFs are compressed after validation.</li>
          <li>Valid one-PDF ZIPs are not zipped again.</li>
          <li>
            Encrypted PDFs are accepted only when the complete filename independently passes every required field.
          </li>
          <li>
            A new User Agreement or 8140 Cert Memo must be digitally signed. An unsigned one is refused when it is
            uploaded and listed as rejected by Sync, with a request for a signed copy. Files already recorded before
            this rule stay accepted.
          </li>
          <li>
            Mixed ZIPs, encrypted ZIPs, multiple-document ZIPs, unsafe paths, oversized files, and non-PDF content are
            rejected.
          </li>
        </ul>
        <h3>Automatic Renaming</h3>
        <ul>
          <li>Sync gives files their standard names; there is no separate Document Renamer button.</li>
          <li>Unchanged files that already have their standard name are not opened again.</li>
          <li>New, changed, loose, and corrected REWORK PDFs get every check that applies to them.</li>
          <li>
            SAAR, DD Form 2875, Form 2875, Access Request, System Access Request, and System Authorization Access
            Request in a filename are named <code>SAAR</code>.
          </li>
          <li>
            DoD Cyber, DoW Cyber, Cyber Cert, Cyber Certificate, Cyber Awareness, and Awareness Challenge are named{' '}
            <code>DoD_Cyber_Cert</code>.
          </li>
          <li>
            User Agreement, General Agreement, Privileged Agreement, combined agreements, and Acceptable Use are named{' '}
            <code>User_Agreement</code>.
          </li>
          <li>
            8140 Cert, 8140 Certification, 8140 Memo, 8140 Letter, Cert Memo, Certification Memo, Cert Letter,
            Certification Letter, and legacy 8570 indicators route to the 8140 Certification Memo folder.
          </li>
          <li>
            Priv or Privileged paired with Training, Course, Responsibilities, Cert, Certificate, or Certification
            routes to Privileged User Training.
          </li>
          <li>
            DTA or Data Transfer Agent paired with Training, Course, Responsibilities, Cert, Certificate, or
            Certification routes to DTA Training. Those files are kept, but DTA Training status comes only from the
            completion date recorded on the User Record.
          </li>
          <li>
            Ambiguous, unidentified, incomplete, or invalid active files are listed under Rework Corrections in the Sync
            review and are marked REWORK in their organization folder when you select them there. Files in unaccepted
            formats are marked REWORK by Sync itself, with no selection. Those that a Full Rescan finds on the system
            folder get the new name at the next Commit.
          </li>
          <li>
            Ambiguous dates, multiple possible document types, identity conflicts, duplicate content under another
            identity, and same-name users across organizations always require operator review.
          </li>
          <li>
            The review panel shows the parsed filename values, exact proposed stored filename, decision reasons, and up
            to three user candidates before any correction is applied.
          </li>
          <li>
            Use <b>Apply to Similar Files</b> only after confirming that the displayed pattern represents the same user,
            organization, and document type.
          </li>
          <li>
            Approved filename patterns are audited and can be listed, edited, or revoked. Revocation flags affected
            documents for review and never silently routes them elsewhere.
          </li>
          <li>No automatic proposal or approved filename pattern skips the complete filename storage gate.</li>
          <li>Archive trees are historical and excluded from automatic renaming.</li>
        </ul>
        <h3>Unarchive for Correction</h3>
        <ul>
          <li>
            Choose <b>Unarchive Evidence</b> under User Administration.
          </li>
          <li>Select a folder or individual ZIP files.</li>
          <li>Review 20 results at a time and select the page or all discovered files.</li>
          <li>Extraction never overwrites an existing PDF.</li>
          <li>
            The source ZIP is kept. The extracted PDF is checked by SHA-256; delete the ZIP by hand if you no longer
            need it.
          </li>
        </ul>
      </section>

      <section id="sync">
        <h2>5. System Folder Sync, Audit Logs, and Backups</h2>
        <h3>Choose the Correct Sync</h3>
        <ul>
          <li>
            <b>Daily Sync:</b> Fast routine processing for new files in each organization root, including REWORK files.
          </li>
          <li>
            <b>Legacy Import:</b> Historical recovery for unmanaged or inconsistently named repositories.
          </li>
          <li>
            <b>Sync Scope — One Organization:</b> Processes one immediate organization folder.
          </li>
          <li>
            <b>Sync Scope — Entire Information System:</b> Processes every organization in the selected system.
          </li>
          <li>
            <b>Full Rescan:</b> Checks every active file again, including network folders. It starts only after the
            start-up checks described under Access Modes have passed. Files it renames or puts into document-type
            folders move on the system folder at the next Commit. When R.A.P.T.O.R. is opened from its Windows launcher,
            a Full Rescan can start while file moves wait for Commit. A waiting move whose file the saved records still
            name at its old place, and not at its new one, is cancelled first when the Full Rescan covers the folder the
            move is from or to and no Commit that stopped has already moved the file; a Full Rescan that covers the
            file&apos;s folder then finds that file where it is and decides again whether it moves. A waiting move in an
            organization that a one-organization Full Rescan does not cover is left as it is. A waiting move back from
            the Archive is cancelled in the same way whenever the saved records do not name the file at its new place;
            when they name the active place it had before it was renamed, the move goes there instead. The audit log
            gets one line for each cancelled or changed move at the next Commit. A waiting move that the saved records
            already follow is left as it is. A filename normalization or document-type filing that the Full Rescan would
            make for such a file is not made, and the reason given is &quot;An earlier move of this file still waits for
            Commit. Commit first, then run Sync again.&quot; That file is listed under Rejected Files in the Sync
            review, and the review can propose its document as Missing although the file exists.
          </li>
          <li>
            <b>Archive check of a Full Rescan:</b> A Full Rescan first looks for files that belong elsewhere: disabled
            SAARs, SAARs in another Archive folder than the SAAR Archive, files in the Superseded folder that are less
            than five years old, and files in an unaccepted format. When R.A.P.T.O.R. is opened from its Windows
            launcher in Full Access, it queues these moves, and the files move on the system folder at the next Commit.
            If a user record gives the file&apos;s exact path, the move also waits until you apply or discard the Sync
            review: the next Commit then makes it when the records no longer name the file at its old place, and cancels
            it when they still do. The next Commit moves any other of these files even if you discard the review, and a
            later Sync may not offer such a file again. Files whose names start with ~$, which Office keeps while a
            document is open, are left alone. A ZIP outside the Archive folders whose name starts with REWORK is not
            changed; its PDF is extracted into the local copy, where the next Daily Sync lists it. It is not extracted
            again while that PDF is in the organization&apos;s folder of the local copy or beside the ZIP on the system
            folder, or while a document that this computer has on record with that PDF is still in its place. Files
            outside the Organizations folder (older folder layouts) still move at once.
          </li>
          <li>
            <b>Archive recovery of a Full Rescan:</b> When an active user&apos;s record has a document that is not at
            its place and an Archive folder of the organization has the file, a Full Rescan puts it back into its
            document-type folder. When R.A.P.T.O.R. is opened from its Windows launcher, it queues the move, and the
            file moves on the system folder at a Commit. If the records already name the file at that place, and the
            Full Rescan gives the file no other name, that is the next Commit. Otherwise the move waits for the Sync
            review, and the next Commit after you apply the review makes it. The file gets a new name only when the
            records get that name; when they still name the file at its place in the document-type folder, it goes there
            under the name it had. The next Commit after you discard the review also puts it there when the records
            already named that place, and otherwise cancels the move. If there is nothing to review, the Sync records
            the place itself and the next Commit makes the move. A cancelled move leaves the file in the Archive, and
            the next Full Rescan finds it again. When one record names the file at that place and another names it in
            the Archive, and you discard the review, the move is left for review in the Recovery Center. A file whose
            move was left for review, or that is the old copy of a document at another place, is put back only after you
            answer it in the Recovery Center. The document stays in the user&apos;s record all the time.
          </li>
          <li>Document-type subfolders cannot be selected as independent Sync scopes.</li>
        </ul>
        <h3>Send Notices from a Group Mailbox</h3>
        <p>
          Open <b>Contact Users</b> and choose <b>Change</b> next to <b>Send From</b>, then enter the Exchange group
          mailbox address. The setting is kept on this computer and applies to every Outlook draft R.A.P.T.O.R.
          prepares: document notifications, individual follow-ups, and Organization Status File emails.
        </p>
        <ul>
          <li>
            If the group mailbox is an account in your Outlook, the draft uses that account. Otherwise it is sent on
            behalf of the mailbox, which needs <b>Send As</b> or <b>Send on Behalf</b> permission from your Exchange
            administrator.
          </li>
          <li>
            Drafts still open for your review; R.A.P.T.O.R. never sends mail itself. Replies go to the group mailbox,
            where <b>Check Outlook</b> can collect them.
          </li>
          <li>
            While a group mailbox is set, a computer without classic Outlook opens no draft, so a notice cannot go out
            from a personal address by mistake.
          </li>
          <li>
            Choose <b>Use My Account</b> to return to your default Outlook account. Every change is recorded in the
            audit log, and each draft&apos;s audit entry names the mailbox it was prepared from.
          </li>
        </ul>
        <h3>Evidence from Outlook</h3>
        <p>
          In Full Access, the Sync window can collect evidence that users email back. Ask users to reply with the
          requested file named in the standard format, such as <b>Brown_Jacob_(LM)_DTA_Training_26AUG2026.pdf</b>. An
          Outlook rule that moves those replies into a dedicated folder keeps the check fast.
        </p>
        <ol>
          <li>
            Choose <b>Sync</b>, then <b>Choose Outlook Folder</b> once on each computer and select the folder in the
            Outlook window. If you choose <b>Check Outlook</b> first, or the saved folder was moved or renamed,
            R.A.P.T.O.R. asks you to choose the folder and then checks it.
          </li>
          <li>
            Choose how far back to read with <b>Look Back</b>: 1 day, 3 days, or 1 to 4 weeks (1 day is the default).
            Messages already checked are skipped quickly, so a short period suits a daily check and a longer one catches
            up after time away.
          </li>
          <li>
            Choose <b>Check Outlook</b>. PDF attachments from that period are copied into their organization folder when
            the sender&apos;s address is the Official Email of a user in this system, the filename names an existing
            organization, and the file is a real PDF.
          </li>
          <li>
            Read the results table. It shows how many attachments were <b>Copied to Organization Folder</b>,{' '}
            <b>Already Recorded</b>, <b>Duplicates</b>, added to <b>Needs Attention</b>, or <b>Skipped</b>. Choose{' '}
            <b>Show Files</b> in any row to see the files and the reason for each.
          </li>
          <li>
            Start <b>Daily Sync</b> and review the results as usual. No user record changes until you approve it.
          </li>
        </ol>
        <ul>
          <li>
            Outlook is only read. Nothing is moved, deleted, flagged, or sent, and each message is checked only once per
            computer.
          </li>
          <li>
            Duplicates are compared by file content, not by name. A PDF is not copied again when the same PDF is already
            waiting for Sync, already held under Needs Attention, or was already copied from another email in the same
            check. The result lists each duplicate and where the original already is. A different PDF with the same name
            as a recorded document is not treated as a duplicate; it is held (see Same Name as Recorded Document below).
          </li>
          <li>
            Attachments that do not match are held under <b>Needs Attention</b> on this computer instead of being
            skipped. Each one shows why it was held, and only the fixes that apply to it:
            <ul>
              <li>
                <b>Organization Not Found:</b> choose the organization. The organization code in the filename is
                corrected to match.
              </li>
              <li>
                <b>Filename Not Recognized:</b> choose the user, organization, document type, and document date (and the
                SAAR type for a SAAR). R.A.P.T.O.R. builds the standard filename and shows it before copying.
              </li>
              <li>
                <b>Unknown Sender:</b> the sender is not a user&apos;s Official Email, or Outlook hid the address.
                Choose the user the file belongs to. This accepts that one file; the user&apos;s Official Email does not
                change.
              </li>
              <li>
                <b>Name Already Waiting:</b> a different file with the same name is already waiting for Sync. Run Sync,
                then choose <b>Retry</b>. The waiting file is never overwritten.
              </li>
              <li>
                <b>Not a Usable PDF:</b> a Word document, scan file, empty file, or a file named .pdf that is not a PDF.
                These can only be dismissed; ask the sender for a PDF.
              </li>
              <li>
                <b>Same Name as Recorded Document:</b> a different PDF has the name of a document already recorded for a
                user, or the recorded copy could not be read to compare them (for example, the shared folder is offline
                or the stored file is damaged). <b>Correct</b> builds a new standard filename for a new document.{' '}
                <b>Copy for Review</b> copies it under its own name to compare it with the recorded version in Daily
                Sync, and writes an audit line. <b>Dismiss</b> keeps the recorded version. Any other correction that
                lands on the name of a different recorded document moves the attachment here instead of copying it.
              </li>
            </ul>
          </li>
          <li>
            <b>Copy to Organization Folder</b> places the corrected file in the organization folder, and Daily Sync
            still checks its content, identity, and document type, marking mismatches REWORK as usual. <b>Dismiss</b>{' '}
            removes only the held copy; the email stays in Outlook. Every correction and dismissal is audited, and at
            most 500 attachments are held.
          </li>
          <li>
            Unusable files from unknown senders are skipped without being held. A file that could not be saved because
            of an Outlook error is tried again on the next check.
          </li>
          <li>
            <b>Already recorded:</b> before anything is copied or held, each PDF is compared with the evidence already
            recorded in this system&apos;s records. An exact copy, even when renamed or sent by someone else, is skipped
            and reported as already recorded for that user and document type, so re-sent copies never reach Sync review.
            Evidence stored as a .pdf.zip is compared by the PDF inside it. A stored file with the same name is always
            compared; the rest are read for about 30 seconds per check and remembered on this computer, so on a large
            system the full comparison builds up over the first few checks.
          </li>
          <li>
            A file sent by one user but named for another, such as a supervisor sending for a team member, is marked so
            you can confirm the identity in Sync review.
          </li>
          <li>
            While Outlook is being read, the rest of R.A.P.T.O.R. keeps working; the system is held only briefly while
            the copies are filed. A check that takes longer than 20 minutes is stopped, and nothing from it is copied.
          </li>
          <li>
            <b>Outlook security prompt:</b> if Outlook shows &quot;A program is trying to access e-mail address
            information&quot;, choose <b>Allow</b> (allowing for 10 minutes is enough for one check). The check waits
            until you answer, and drafts wait about 10 seconds before reporting that an Outlook window is open. If the
            prompt appears every time, ask your IT administrator about Outlook&apos;s programmatic access setting.
          </li>
          <li>
            Requires the classic desktop Outlook app. The new Outlook app cannot be read by other programs, and some
            organizations block programmatic access; the Sync window shows the reason if Outlook refuses.
          </li>
          <li>Every check is recorded in the audit log with message and file counts. Email bodies are never stored.</li>
        </ul>
        <h3>Sync Behavior</h3>
        <ul>
          <li>New SAARs create users before supporting evidence is matched.</li>
          <li>
            Correctly named supporting evidence for a person with no user record proposes a new user with the SAAR and
            Official Email marked Missing. An older document counts too, and a Full Rescan finds the ones already in the
            system folder; one that has expired shows as Overdue. DTA Training stays Missing until you enter its
            completion date. Clear the check box for anyone you do not want to add; the next Full Rescan lists them
            again while their files are in the active folders.
          </li>
          <li>
            A PDF in an organization folder whose name does not pass the file name check, but begins with a Last and
            First Name, can propose that person too when a Sync lists the file and the person has no user record in that
            organization. The SAAR, Official Email and every document are Missing: the file itself is not recorded until
            its name passes the check. A name that passes has the form <code>Last_First_(ORG)_Document_DDMMMYYYY</code>,
            with a document type the app recognises and a date that is not in the future. This covers a file with a
            REWORK marker whose name is still refused. One person gives one proposal, however many such files there are.
          </li>
          <li>
            A proposal from a file name alone starts unselected, because a file name can look like a person without
            naming one: select its check box to add the person. Until the file is renamed, a later Sync that lists it
            can propose the same person again, still unselected; this includes a person you added and later deleted. If
            you change the name in the review, or choose an existing user record, rename the file to match.
          </li>
          <li>
            Among other checks, a file name proposes nobody when a name word has a digit, has one letter, is a document
            word, month, weekday or name suffix the app knows, or holds between hyphens or apostrophes a document word
            or weekday of three letters or more; when a name, or the two names together, is the organization folder that
            holds the file or the organization tag in the file name; when the two names together are the organization of
            a user in the system or of a person proposed in the same Sync, or one name is, unless that name is written
            with small letters and the organization is not written the same way (Ng beside the organization NG is read
            as a person); when the two names together are the first two words of any of these organizations that has
            three words or more; or when the name resembles another person proposed in the same Sync. A word after the
            name that the app does not know from the file names of people&apos;s documents may belong to a longer name
            or a title, so the file name proposes nobody unless the name is also followed by a word the app takes as
            naming a person&apos;s document, such as SAAR, Cert, Training or Memo, by a weekday, by a part with a digit
            (in parentheses too), or by parentheses that come directly after the name or its middle initial, where the
            organization tag goes. The app reads the first two words as the Last and First Name (a surname prefix such
            as Van or St stays with the Last Name when two more words follow). So a longer name, such as{' '}
            <code>Doe_Mary_Jane_Cert</code>, is proposed with its first two words only: Doe, Mary. That word list is not
            complete, so check each of these proposals before you select it.
          </li>
          <li>
            In Rework Corrections, a PDF listed only because its name was refused starts unselected, and one you leave
            unselected stays under Clean Up and does not by itself reopen the review. A ZIP with an invalid name starts
            selected.
          </li>
          <li>
            When a discovered identity resembles an existing user, Sync shows possible matches based on reversed names,
            common nicknames, close spelling, initials, organization, or Official Email. For a person proposed from a
            file name alone, a name whose words are all part of a longer existing name is a possible match too, and so
            is an existing user whose whole name is found in the two words read as the name and the unknown words right
            after them, as separate words or joined together.
          </li>
          <li>
            The operator must select the correct existing user record or explicitly confirm a new user. R.A.P.T.O.R.
            never merges a possible match automatically.
          </li>
          <li>
            Each confirmed evidence match displays the destination user record before changes are applied. A matched
            document never replaces a newer one of the same type on that record.
          </li>
          <li>
            A SAAR matched to an In Progress user starts unchecked, because the user&apos;s SAAR belongs to the open
            SAAR request. Check it only for the completed SAAR, then choose <b>Close Out</b> in SAAR Requests. The
            user&apos;s other documents are checked as usual.
          </li>
          <li>The newest valid file date controls each user requirement.</li>
          <li>Duplicates, collisions, and conflicts are review items and do not stop unrelated work.</li>
          <li>
            A file that matches an open SAAR request is never offered for REWORK. The Sync review lists it, unticked,
            under <b>Belongs to an open SAAR request</b>, and Sync leaves it where it is. In Full Access in the Windows
            application, <b>Move to New SAARs Folder</b> moves a PDF that sits directly in the organization folder into
            that organization&apos;s New SAARs folder in the local copy on this computer, where Sync no longer lists it.
            The move drops a <code>REWORK_</code> prefix and adds <code> (2)</code> to <code> (20)</code> when a
            different file already has the name; the message after the move names each file as it is now called. To add
            it to its request, choose <b>Add Returned SAARs</b> in SAAR Requests and pick it from that folder. The move
            never replaces or deletes a file, and leaves the file in place if the same file is already waiting in that
            folder or if it changed after Sync read it. If Full Access ends partway, the files already moved leave the
            review and the message says how many were not moved. Files an earlier Sync marked REWORK get a hint with one
            button to move them all.
          </li>
          <li>Stop Sync discards uncommitted scan results while retaining safe recovery checkpoints.</li>
          <li>Failed individual files are logged while the remaining files continue.</li>
          <li>
            If Full Access could not be renewed, Sync preserves the existing records, pauses without creating a second
            audit failure, and provides a reconnect path.
          </li>
          <li>
            Deferred cleanup remains available from <b>Clean Up</b> after Sync Review closes.
          </li>
          <li>
            You may start another Sync without logging off. The new Sync starts a fresh review and does not carry the
            previous result list forward. Updates already applied to the local copy remain available for the next
            Commit.
          </li>
        </ul>
        <h3>Local-First Session</h3>
        <ul>
          <li>R.A.P.T.O.R. uses a Windows-user-protected local copy for responsive editing.</li>
          <li>
            Changes remain local until <b>Commit Session</b> saves them to the system folder. While a Commit runs, a
            change to a record is not saved, and R.A.P.T.O.R. says so. Make it again when the Commit has finished.
          </li>
          <li>
            After <b>Commit Complete</b>, the backup and other copies may still be written for a while. The storage
            status says so. You can keep editing. Your changes are saved on this computer and go with the next Commit.
            Another Commit, Sync, Clean Up, Map, Restore, Verify Storage, Outlook drafts, and other actions that use the
            system folder can start when the copies have finished. <b>Log Off</b> waits for the copies and then commits
            your new changes. If the backup could not be written, the storage status keeps saying so until the next
            Commit is complete or <b>Verify Storage</b> passes.
          </li>
          <li>
            Other operators cannot take Full Access while a Commit runs in the background. If R.A.P.T.O.R. closes before
            the Commit finishes, it continues the next time you open R.A.P.T.O.R. on the same computer, unless someone
            took Full Access in between. Then it stops, and your changes stay in the local copy. If the records were
            already in the system folder, they stay there, but their backup may be missing. The audit log then says so.
          </li>
          <li>
            If R.A.P.T.O.R. says that it cannot delete the file of a background Commit, another program may have the
            file open. You cannot save or Commit until the file is gone. Try again in a minute. Changes saved before the
            Commit are kept in the local copy.
          </li>
          <li>Only changed files and changed organization data are written at each Commit.</li>
          <li>Successful files move to the local Complete area for manual review; nothing is deleted automatically.</li>
          <li>
            Files in Complete are final local copies and are never resubmitted; only Pending Upload or the organization
            root, including REWORK files, can supply new evidence.
          </li>
          <li>A clean manual commit prevents a redundant shutdown commit.</li>
          <li>Network retry, journaling, checksums, and resumable operations protect slow or interrupted shares.</li>
        </ul>
        <h3>Audit and Error Records</h3>
        <ul>
          <li>
            Consequential actions are written to <code>System/Audit Logs</code>.
          </li>
          <li>
            In Full Access, audit lines about work that is only in your local copy are first kept protected on this
            computer: edits to users and the file moves they queue, the system record, organizations, approved filename
            patterns, SAAR requests, answers to file moves left for review, and changed file versions that Apply
            records. The next Commit writes them to the audit log just before the records, each with the time the work
            was done and the operator who did it. They can be written sooner: after the next start with Full Access,
            when nothing else waits for Commit, or just before a restore or reset replaces uncommitted changes.
          </li>
          <li>
            Lines about queued file moves are written at once when one of the files can have been moved in the system
            folder already, for example a file that is not in an organization folder or a move that ended in an error.
          </li>
          <li>
            Audit lines about file moves made at Commit are also kept there first and are written to the audit log at
            the end of that Commit. If they cannot be written then, they wait for the next Commit from this computer.
          </li>
          <li>
            All other audit lines are written at once: sessions, Commits, restores, Outlook drafts, exports, reports,
            errors, and the file work of Sync, Clean Up, and Document Renamer.
          </li>
          <li>
            If a line cannot be kept on this computer, it is written to the audit log at once. When you close
            R.A.P.T.O.R. without a Commit, its shutdown line gives the number of lines that wait.
          </li>
          <li>
            Audit entries use ISO 8601 UTC time, the operator&apos;s full name and verified Windows ID, sequence,
            previous hash, and entry hash.
          </li>
          <li>Viewing, searching, filtering, and theme changes are not audited.</li>
          <li>
            Operational failures append to one daily text report under <code>System/Error Reports</code>. In Full Access
            the entry is kept in the local copy first and copied there at the next Commit (to a numbered overflow file
            if the daily file is full); Read-Only writes it straight away. If Read-Only cannot reach the system folder,
            the entry is kept in the local copy&apos;s <code>System/Error Reports/Fallback</code>, which Commit never
            copies.
          </li>
          <li>
            Use <b>View Audit Log</b> to verify the chain and review entries. Lines that still wait on this computer are
            listed apart from the verified entries, under <b>Waiting for Commit</b>.
          </li>
          <li>
            Use <b>Export Independent Audit Receipt</b> to preserve the verified chain head outside the system folder.
            The receipt does not cover lines that are waiting for Commit.
          </li>
        </ul>
        <h3>Backups and Recovery</h3>
        <ul>
          <li>
            The app keeps a daily backup under <code>System/backup</code>. The newest usable backup is checked at every
            Full Access start, usually in the background after it opens, and a backup is checked before it is restored.
          </li>
          <li>
            Use <b>Restore Backup</b> to verify and restore a selected backup.
          </li>
          <li>
            A restore backs up the current records first. If they are damaged, the damaged records file is kept under{' '}
            <code>System/Database Catalogs</code> instead. Evidence files are never deleted.
          </li>
          <li>
            When a restore replaces uncommitted changes on this computer, a copy is kept first, named{' '}
            <code>before-restore</code> with the date and time. To find it, open the local copy folder, go up two
            folders, open <code>Recovery Archives</code>, then open the folder there with the same name as the local
            copy folder. The audit log gives its name.
          </li>
          <li>
            <b>Restore Earlier Records</b> in the Recovery Center needs an open Full Access session. When damage keeps
            Full Access closed, restore a backup from the recovery panel.
          </li>
          <li>The Recovery Center offers reconnect, remap, verify, refresh, restore, retry, or safe logoff.</li>
          <li>
            If the records, backup, or audit log fail a check, editing may be limited, but recovery actions remain
            available.
          </li>
          <li>Idle shutdown begins only after active processing finishes.</li>
        </ul>
      </section>

      <section id="reconciliation">
        <h2>6. Reconciliation and Temporary Exceptions</h2>
        <h3>Reconciliation</h3>
        <ul>
          <li>Reconciliation compares the active evidence in the records with current active locations.</li>
          <li>
            It reports collisions, duplicate identities or emails, possible duplicate users, changed hashes,
            organization conflicts, and contradictory account states.
          </li>
          <li>
            Possible duplicate users include reversed names, common nicknames, matching initials, and close spelling.
            The operator must review and correct the records; Reconciliation never merges them.
          </li>
          <li>It ignores unrecorded evidence, REWORK files, and files in Archive or an existing Rework folder.</li>
          <li>Missing requirements remain in normal reporting and are not Reconciliation issues.</li>
          <li>Reconciliation is read-only and never moves files or changes records.</li>
          <li>
            Choose <b>Generate PDF Report</b> for a correction reference copied to <code>System/Reports</code> at the
            next Commit.
          </li>
        </ul>
        <h3>Temporary Exceptions</h3>
        <ul>
          <li>
            Open a User Record and choose the requirement, approving official, justification, and expiration date. An
            exception can last at most one year from the day it is recorded. If more time is approved, record a new
            exception when it ends.
          </li>
          <li>The underlying Missing or Overdue status remains visible.</li>
          <li>
            An exception covers an item only while it is Missing or Overdue. Those items show the exception in the
            directory, reports, and CSV exports, and are left out of notification drafts.
          </li>
          <li>
            Once the item is current again, the exception stays on record through its end date but no longer applies:
            the item is not shown as excepted and due-soon reminders go out. The User Record shows{' '}
            <i>Exception on record through</i> the end date with <b>Revoke Exception</b>. If the item lapses again
            before then, the exception covers it again.
          </li>
          <li>Expired exceptions stop applying but remain in history.</li>
          <li>
            An exception never makes a user compliant. A user whose every missing or overdue item is under an active
            exception is <i>Not Compliant — only under exception</i> in the User Record, and is counted as Not Compliant
            on the dashboard, in the directory, in exports, and in the Compliance Trend.
          </li>
        </ul>
      </section>

      <section id="exports">
        <h2>7. Reports, Exports, and Notification Messages</h2>
        <h3>Share with Organizations</h3>
        <ul>
          <li>
            Choose <b>Share with Organizations</b> at the top of the User Directory. Select the organizations; each
            shows its active users and whether an ISSM or ISSO email is recorded.
          </li>
          <li>
            <b>Create PDF</b> or <b>Email Each Organization</b> opens Compliance Snapshot (PDF) with this system and
            those organizations already chosen.
          </li>
          <li>
            <b>Download CSV</b> saves one row per active user in those organizations, with Compliance first. In Progress
            users are left out of the CSV and the Status File, and the window says how many.
          </li>
          <li>
            <b>Create Status File</b> opens the Organization Status File for the one selected organization.
          </li>
          <li>
            Under Spreadsheet (CSV) or Organization Status File, <b>Email Each Organization</b> opens one Outlook draft
            per selected organization, addressed to its ISSM and ISSO, with that organization&apos;s own file attached.
            Nothing is sent automatically.
          </li>
          <li>
            Organizations with no ISSM or ISSO email are skipped and listed. To encrypt a Status File with a passphrase,
            create it for one organization instead.
          </li>
        </ul>
        <h3>Compliance Snapshot (PDF)</h3>
        <ul>
          <li>
            Choose <b>Compliance Snapshot (PDF)</b> under <b>Reports &amp; Oversight</b>. This is the PDF report; the{' '}
            <b>Organization Status File</b> below is a different, read-only file for an ISSO to open in R.A.P.T.O.R.
          </li>
          <li>
            Select the organizations and the reporting date. <b>Select All</b> and <b>Clear</b> check or uncheck every
            organization.
          </li>
          <li>
            Disabled users are excluded. In Progress users are not in any figure; when the selected organizations have
            any, the summary shows one line, <i>In Progress (account pending): N</i>.
          </li>
          <li>
            The PDF includes report identity, UTC time, operator, versions, scope, totals, aging, exceptions, and
            required breakdowns. Its summary counts <b>Not Compliant Users</b> and, among them,{' '}
            <b>Not Compliant Only Under Exception</b>.
          </li>
          <li>
            A copy is kept in the local copy and copied to <code>System/Reports</code> at the next Commit. Until then
            Read-Only users and other computers do not see it; an Outlook draft attaches the local copy. A report whose
            local copy no longer matches its SHA-256, or lost its SHA-256 file in an interrupted save, is moved to the
            local copy&apos;s <code>System/Reports/Rejected</code> for review and shown once as a Commit warning.
          </li>
          <li>
            A report for a system other than the one you are working in is written to that system&apos;s{' '}
            <code>System/Reports</code> straight away, while R.A.P.T.O.R. holds its Full Access for a moment, because
            that system has no Commit on this computer.
          </li>
        </ul>
        <h3>Email Each Organization Its Compliance Snapshot</h3>
        <ul>
          <li>
            In <b>Compliance Snapshot</b>, check <b>Email Each Organization Its Own Compliance Snapshot</b>, then check
            the contact positions to address, such as <b>ISSM</b> and <b>ISSO</b>.
          </li>
          <li>
            Each selected organization gets its own PDF covering only its active users. Every PDF is audited and copied
            to <code>System/Reports</code> at the next Commit like any other Compliance Snapshot.
          </li>
          <li>
            Each organization&apos;s PDF is attached to its own Outlook draft, addressed to its{' '}
            <b>Organization Contacts</b> in the checked positions. Up to 20 addresses go on the To line.
          </li>
          <li>
            An organization with no email address for the checked positions is listed and skipped. Add one in
            Organization Contacts and run it again.
          </li>
          <li>Drafts open one at a time. Review each draft before sending. R.A.P.T.O.R. never sends email.</li>
          <li>
            This needs R.A.P.T.O.R. opened from its Windows launcher, and Microsoft Outlook. If Outlook asks whether to
            allow access, choose <b>Allow</b>.
          </li>
        </ul>
        <h3>CSV Export</h3>
        <ul>
          <li>Set User Directory filters first.</li>
          <li>
            Choose <b>Export CSV</b> beside Add User.
          </li>
          <li>The export contains the complete filtered result, not only the visible page.</li>
          <li>
            To export one organization, choose it in the <b>Organization</b> filter first. The file is named with the
            system, organization, and date.
          </li>
          <li>
            Each user is one row. The first column, <b>Compliance</b>, says <b>Compliant</b>, <b>Not Compliant</b>,{' '}
            <b>In Progress</b>, or <b>Disabled</b>. In Excel, choose <b>Data &gt; Filter</b> and filter that column. An
            In Progress user&apos;s SAAR column says <b>In Progress</b>, or <b>Present (awaiting Close Out)</b> once a
            current SAAR is filed, as in the directory.
          </li>
          <li>
            <b>Requirements not met</b> and <b>Action needed</b> list what each user still needs, such as{' '}
            <i>DoD Cyber Cert: Overdue 12 Days</i>. Each requirement also has its own column; one a user does not need
            says <b>Not required</b>.
          </li>
          <li>
            A user is compliant when every required item is current. An item due within 30 days still counts as current.
            An approved exception on a missing or overdue item is shown beside it but does not make the user compliant,
            matching the dashboard totals. The last column, <b>Only under exception</b>, says <b>Yes</b> for a Not
            Compliant user whose every missing or overdue item is under an active exception, <b>No</b> for other active
            users, and is blank for disabled users.
          </li>
          <li>
            Use <b>Reset Filters</b> before exporting all users in the selected system.
          </li>
        </ul>
        <h3>Organization Status File</h3>
        <ul>
          <li>
            Choose <b>Share with Organizations</b> at the top of the User Directory, select one organization, then{' '}
            <b>Create Status File</b>. It makes a read-only <code>.raptor-status.json</code> file for one organization,
            which its ISSO opens with <b>Open Organization Status File</b> (called Open Organization Snapshot in older
            versions). For a PDF report, use Compliance Snapshot (PDF).
          </li>
          <li>
            Select one organization. Its ISSO email is filled in from Organization Contacts when one is recorded; you
            can change it.
          </li>
          <li>
            Include disabled users in the status file. In Progress users are never included, and the window says how
            many were left out.
          </li>
          <li>Use passphrase encryption for transport outside the protected system folder.</li>
          <li>
            An unencrypted status file is checked for file damage only; anyone could edit it and recompute its checksum.
            Encrypt it when the recipient must trust that it was not altered.
          </li>
          <li>Send the passphrase separately.</li>
          <li>
            The recipient opens the status file in the standalone R.A.P.T.O.R. executable without access to the system
            folder.
          </li>
        </ul>
        <h3>Contact Users</h3>
        <p>
          With Full Access, select <b>Contact Users</b> beside the dashboard menus. If a Missing, Due Within 30 Days, or
          Overdue figure set the directory&apos;s status filter, Contact Users opens on that status. Choose the{' '}
          <b>Organization</b>, <b>Compliance Status</b>, and <b>Document Type</b> at the top, then how to contact:
        </p>
        <ul>
          <li>
            <b>Contact Individual Users</b> emails every user with the selected status and document type in BCC batches,
            and below that prepares one draft per user listing all of their outstanding requirements. Check{' '}
            <b>Batch by Organization</b> to give each organization&apos;s users their own batches.
          </li>
          <li>
            <b>Contact Organizations</b> offers <b>Email Each Organization&apos;s Users</b>: BCC batches holding one
            organization&apos;s users each, for organizations emailed directly. It also prepares one Organization Notice
            per organization that turned off Direct User Email, at its group email. Check{' '}
            <b>Include All Overdue and Missing Documents</b> to have both cover every overdue or missing document
            instead of the selected type. A BCC draft cannot be personal, so it lists the documents found in that batch
            and asks each user to check which apply to them; each User Record records only that user&apos;s own
            documents. <b>Share with Organizations</b> there emails each organization&apos;s status to its ISSM and
            ISSO.
          </li>
          <li>
            <b>Contact All Users</b> prepares a general message to every active user. The filters do not apply to it.
            Check <b>Batch by Organization</b> to send each organization its own batch, with a group-emailed
            organization&apos;s group email in its own batch.
          </li>
        </ul>
        <ol>
          <li>
            Open one User Record, or open <b>Contact Users</b>.
          </li>
          <li>Select the organization, compliance status, and document type, then how to contact.</li>
          <li>Review recipients and exclusions.</li>
          <li>Open each Outlook draft and review it before sending.</li>
        </ol>
        <ul>
          <li>Recipients are placed in BCC for bulk drafts.</li>
          <li>
            Every Outlook draft subject uses one format: <b>Tag — System — Topic — Detail</b>. Examples:{' '}
            <i>Action Required — ALPHA — DTA Training — Due Within 30 Days</i>,{' '}
            <i>Action Required — ALPHA — Account Documents — Contact Attempt 2</i>, and{' '}
            <i>For Review — ALPHA — Organization Status File — GOV</i>.
          </li>
          <li>SAAR appears only in Missing notifications because it does not expire.</li>
          <li>User Agreement notices attach the approved User Agreement template.</li>
          <li>
            8140 notices attach the newest approved template matching
            Last_First_(Org)_8140_Qualification_Memo_DDMMMYYYY.pdf.
          </li>
          <li>
            8140 notices state that DoD 8570 has been superseded by DoD 8140, request only the completed memo, explain
            that certification copies are no longer required, and warn that users may not self-certify.
          </li>
          <li>
            Every automated message warns that required form fields must be completed before a digital signature can be
            applied.
          </li>
          <li>DoD Cyber and Privileged User Training notices include their official training links.</li>
          <li>The required filename and rejection warning are highlighted in yellow.</li>
          <li>Messages explain the annual revalidation requirement and show a filename example.</li>
          <li>Messages use the Sir/Ma&apos;am salutation and never request credentials.</li>
          <li>Draft attempts are recorded in the User Record and clear when the evidence is updated.</li>
          <li>R.A.P.T.O.R. prepares drafts but never sends email automatically.</li>
        </ul>
        <h3>Email Each User All Outstanding Requirements</h3>
        <p>
          In <b>Contact Individual Users</b>, below the batches, <b>Email Each User All Outstanding Requirements</b>{' '}
          lists every enabled user, in the selected organization, who has a requirement that is missing, overdue, or due
          within 30 days. In Progress users are listed too, marked In Progress, for their other requirements; the SAAR
          is left out because their open SAAR request covers it. Each user gets one Outlook draft covering all of those
          requirements, the same draft <b>Prepare Outlook Draft</b> makes in their User Record, with any forms they need
          attached.
        </p>
        <ul>
          <li>
            Select <b>Prepare Next Draft</b> to work down the list, or <b>Prepare Draft</b> beside a user. Drafts open
            one at a time so you can review each one.
          </li>
          <li>Each draft is audited and recorded in the User Record as a contact attempt.</li>
          <li>
            Missing or overdue requirements under an active exception are left out. Users whose organization is emailed
            as a group are left out because its Organization Notice covers them (organization notices leave In Progress
            users out, so an In Progress user there is not emailed), and users without a valid Official Email are
            counted but not emailed.
          </li>
        </ul>
        <h3>Email All Active Users</h3>
        <p>
          In <b>Contact Users</b>, <b>Contact All Users</b> shows <b>Email All Active Users</b>, which prepares a
          general message to every active user of the selected information system, such as a maintenance notice. In
          Progress users are left out, as they are from document notifications, BCC batches, and organization notices.
        </p>
        <ol>
          <li>
            Choose the subject tag (<b>Notice</b>, <b>Action Required</b>, or <b>For Review</b>), enter a topic, and
            optionally a detail. The subject follows the standard format, for example{' '}
            <i>Notice — ALPHA — System Maintenance — 15 DEC 2026</i>.
          </li>
          <li>Optionally type the message, or write it in Outlook.</li>
          <li>Open each batch, review the draft, and send it yourself.</li>
        </ol>
        <ul>
          <li>Every address goes in BCC, so recipients never see each other. Drafts never have a To address.</li>
          <li>Lists are split into batches of up to 40 recipients, each address appearing once.</li>
          <li>Disabled users are left out, and the window shows how many active users have no valid Official Email.</li>
          <li>
            Each batch is recorded in the audit log before its draft opens. These messages are not compliance notices,
            so nothing is added to User Records.
          </li>
        </ul>
      </section>

      <section id="archive">
        <h2>8. Review Archived Evidence</h2>
        <ul>
          <li>SAAR history is retained permanently in the organization SAAR Archive.</li>
          <li>Other archived evidence follows the configured five-year retention workflow.</li>
        </ul>
      </section>
      <footer>
        R.A.P.T.O.R. is an administrative evidence-management tool. Operators remain responsible for source-document
        accuracy, approvals, access decisions, and records policy.
      </footer>
    </main>
  );
}
