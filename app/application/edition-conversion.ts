/**
 * A shared folder R.A.P.T.O.R. last saved can be read by A.U.D.I.T., but A.U.D.I.T. saves it only after an operator
 * converts it: the launcher then writes catalog v8, which R.A.P.T.O.R. refuses to open, so R.A.P.T.O.R. can never drop
 * the per-system rules A.U.D.I.T. keeps. The operator decides once, in Full Access, with what it means spelled out.
 */
export const raptorSystemKeptMessage='This information system is still a R.A.P.T.O.R. system. Full Access was not opened because it was not converted to A.U.D.I.T.; Read-Only Access remains available.';

/** The operator chose to keep a R.A.P.T.O.R. system as it is: a decision, not a failure, so no error report is written. */
export class RaptorSystemKeptError extends Error{constructor(){super(raptorSystemKeptMessage);this.name='RaptorSystemKeptError'}}
export const raptorSystemKeptContext='Full Access needs a one-time conversion to A.U.D.I.T.';
export const raptorSystemKeptHealth='Storage verified. Kept as a R.A.P.T.O.R. system, so it is open in Read-Only Access.';

export function auditConversionRequest(systemName?:string){
 const name=systemName?.trim()||'This information system';
 return{
  title:'Convert This System to A.U.D.I.T.?',
  summary:`${name} was last saved by R.A.P.T.O.R. A.U.D.I.T. can show it now, but before Full Access can save any change, its shared database must be converted to A.U.D.I.T.`,
  items:[
   'Every user, evidence record, exception, and audit entry is kept.',
   'After conversion, R.A.P.T.O.R. no longer opens this system. Anyone still using R.A.P.T.O.R. for it must move to A.U.D.I.T.',
   'The conversion is recorded in the audit log.',
   'Choose Cancel to keep it as a R.A.P.T.O.R. system and continue in Read-Only Access.',
  ],
  confirmLabel:'Convert and Open Full Access',
  danger:true,
 };
}
