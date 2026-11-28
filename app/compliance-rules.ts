import {canonicalArtifactKind} from './filename-utils.ts';
import {dayNumberOfUtcDate,fallbackTimeZone,localDayNumber} from './compliance-time-zone.ts';
import {defaultRequirementPolicy,dueSoonDaysUnder,renewalMonthsUnder,type RequirementPolicy} from './domain/requirement-policy.ts';

/** The kinds the built-in rules renew every year. A system's own policy may set other periods. */
export const annualRevalidationKinds=[
 'DoD Cyber Cert',
 'User Agreement',
 '8140 Cert Memo',
 'Privileged User Training Cert',
 'DTA Training',
] as const;

const annualRevalidationKindSet=new Set<string>(annualRevalidationKinds);

export function isAnnualRevalidationRequirement(kind:string){
 return annualRevalidationKindSet.has(canonicalArtifactKind(kind));
}

/**
 * The calendar due date (stored as UTC midnight) a renewal period after the evidence date, or undefined for evidence
 * that never expires. Whole years keep the date (a 29 FEB date falls due on 1 MAR); other periods that land past the
 * end of a shorter month fall due on that month's last day.
 */
export function requirementDueDate(kind:string,evidenceDate:Date,policy:RequirementPolicy=defaultRequirementPolicy){
 const months=renewalMonthsUnder(policy,kind);
 if(months===undefined)return;
 const due=new Date(evidenceDate);
 if(months%12===0){due.setUTCFullYear(due.getUTCFullYear()+months/12);return due}
 const target=evidenceDate.getUTCMonth()+months,year=evidenceDate.getUTCFullYear()+Math.floor(target/12),month=target%12,lastDay=new Date(Date.UTC(year,month+1,0)).getUTCDate();
 return new Date(Date.UTC(year,month,Math.min(evidenceDate.getUTCDate(),lastDay)));
}

/**
 * Days from today to the due date in the system's time zone: 0 on the due
 * date, negative once overdue. Undefined for evidence that never expires.
 */
function daysToDue(kind:string,evidenceDate:Date,asOf:Date,timeZone:string,policy:RequirementPolicy){
 const due=requirementDueDate(kind,evidenceDate,policy);
 return due?dayNumberOfUtcDate(due)-localDayNumber(asOf,timeZone):undefined;
}

/** Evidence stays Current through its due date and is Overdue from the next local day. */
export function evidenceStatusAt(kind:string,evidenceDate:Date,asOf:Date,timeZone=fallbackTimeZone(),policy:RequirementPolicy=defaultRequirementPolicy):'Current'|'Overdue'{
 const days=daysToDue(kind,evidenceDate,asOf,timeZone,policy);
 return days!==undefined&&days<0?'Overdue':'Current';
}

export function evidenceDaysOverdue(kind:string,evidenceDate:Date,asOf:Date,timeZone=fallbackTimeZone(),policy:RequirementPolicy=defaultRequirementPolicy){
 const days=daysToDue(kind,evidenceDate,asOf,timeZone,policy);
 return days!==undefined&&days<0?-days:0;
}

/** Days until due when within the system's Due Soon window (30 days built in; 0 means due today); otherwise undefined. */
export function evidenceDaysUntilDue(kind:string,evidenceDate:Date,asOf:Date,timeZone=fallbackTimeZone(),policy:RequirementPolicy=defaultRequirementPolicy){
 const days=daysToDue(kind,evidenceDate,asOf,timeZone,policy);
 return days!==undefined&&days>=0&&days<=dueSoonDaysUnder(policy)?days:undefined;
}
