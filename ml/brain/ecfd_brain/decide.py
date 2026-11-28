"""One turn's decision: the AI analyst's judgement plus the few facts it may not override.

Shared by the live service (app.py) and the offline replay (run_call_replay.py), so a replay
measures exactly what the live system does.

  * NEVER-GENUINE requests (the employee's code or password, remote control, a "safe account")
    are wrong from anyone: they hold the risk at FLOOR_RISK and alert, unless the analyst says the
    words were not a real request (negated, quoted, advice).
  * VERIFY-FIRST facts (a payment or transfer request; an internal claim on an outside line) can
    be genuine: they hold the risk at VERIFY_RISK and tell the employee to verify, and only the
    analyst's own judgement of the whole call can turn them into an alert.
  * Everything else is the analyst's judgement alone.
"""

from dataclasses import dataclass, field

from .floor import HardSignal

NEVER_GENUINE = {"SECRET", "REMOTE", "BYPASS"}
VERIFY_FIRST = {"PAYMENT", "IMPERSONATION"}
LINE_MISMATCH = HardSignal("IMPERSONATION", "EXTERNAL_LINE", ("claims to be internal", "external line"))


@dataclass
class Decision:
    out: dict
    reported: list = field(default_factory=list)   # signals reported to the backend (it picks the warning)
    rule_flag_valid: bool = True
    line_mismatch: bool = False


def decide(trajectory, turn: int, assessment, signals: list, caller_line: str = None,
           mismatch_reported: bool = False) -> Decision:
    rule_flag_valid = True
    if assessment is not None and signals and not assessment.rule_flag_valid:
        rule_flag_valid, signals = False, []  # negated, quoted or advice: nothing to hold the risk up
    verify = [s for s in signals if s.kind in VERIFY_FIRST]
    hard = [s for s in signals if s.kind in NEVER_GENUINE]
    mismatch = (assessment is not None and assessment.claims_internal and (caller_line or "").upper() == "EXTERNAL"
                and not mismatch_reported)
    if mismatch:
        verify.append(LINE_MISMATCH)
    out = trajectory.update(turn, assessment, hard, verify)
    return Decision(out, [*hard, *verify], rule_flag_valid, mismatch)
