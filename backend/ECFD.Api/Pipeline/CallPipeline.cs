using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ECFD.Application.Alerts;
using ECFD.Application.Audio;
using ECFD.Application.Interfaces;
using ECFD.Application.Risk;
using ECFD.Application.Voice;
using ECFD.Infrastructure.MLClients;
using ECFD.Domain.Entities;
using ECFD.Domain.Enums;

namespace ECFD.Api.Pipeline;

/// <summary>What one analysed turn returns to the caller of the pipeline (and the demo API).</summary>
public record TurnResult(Guid SessionId, string Text, string Speaker, string AsrModel, float AsrConfidence,
    List<TacticMatch> Tactics, string Stage, int RiskScore, string Severity);

/// <summary>
/// The call pipeline shared by real PBX calls and the dashboard's simulated calls:
/// transcript turn -> rules (tactics, attack stage, risk) instantly, plus the AI call analyst in the
/// background (ADR-0005), with every step pushed to the dashboard over SignalR.
/// </summary>
public class CallPipeline
{
    public const string RulesAlertTitle = "CRITICAL: Potential Social Engineering Attack";
    public const string AnalystAlertTitle = "AI analyst: social engineering in progress";

    private readonly IServiceProvider _services;
    private readonly ISignalRNotifier _notifier;
    private readonly IAttackProgressionEngine _progressionEngine;
    private readonly IRiskEngine _riskEngine;
    private readonly ILogger<CallPipeline> _logger;
    private readonly CallLogStore? _callLog;

    private readonly ConcurrentDictionary<Guid, CallSession> _active = new();
    // Utterances whose final transcription has started: a late live (partial) result must not overwrite it.
    private readonly ConcurrentDictionary<string, byte> _finalizedUtterances = new();
    // Anti-spoofing scores of each call's caller sentences, combined into one call-level score.
    private readonly ConcurrentDictionary<Guid, VoiceSpoofTracker> _voice = new();
    // Sentences queued or being transcribed, per call, with when their speaker stopped talking.
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, DateTime>> _pending = new();
    // Per sentence being spoken: which live words are confirmed, so they stop changing on screen.
    private readonly ConcurrentDictionary<string, LiveTextStabilizer> _liveText = new();
    // Per caller sentence: the analyst's answer, so a rule match waits for it before anyone is alerted.
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<AnalystResult?>> _analystAnswers = new();

    public CallPipeline(IServiceProvider services, ISignalRNotifier notifier, IAttackProgressionEngine progressionEngine,
        IRiskEngine riskEngine, ILogger<CallPipeline> logger, CallLogStore? callLog = null)
    {
        _callLog = callLog;
        _services = services;
        _notifier = notifier;
        _progressionEngine = progressionEngine;
        _riskEngine = riskEngine;
        _logger = logger;
    }

    // The ML clients are transient (typed HttpClients), so resolve them per use.
    private IAsrClient Asr => _services.GetRequiredService<IAsrClient>();
    private INlpClient Nlp => _services.GetRequiredService<INlpClient>();
    private IAnalystClient Analyst => _services.GetRequiredService<IAnalystClient>();
    private IAntiSpoofClient AntiSpoof => _services.GetRequiredService<IAntiSpoofClient>();
    // Resolved per use: the telephony warner depends on the call sink, which depends on this pipeline.
    private IEmployeeWarner? Warner => _services.GetService<IEmployeeWarner>();

    /// <summary>On a PBX call, speak the fitting warning into the employee's ear. Never blocks or fails the turn.</summary>
    private void WarnEmployee(CallSession session, IEnumerable<string>? hardSignals, TranscriptSegment? trigger = null)
    {
        var warner = Warner;
        if (warner == null)
        {
            return;
        }
        List<EvidenceType> evidence;
        lock (session)
        {
            evidence = session.EvidenceList.Select(e => e.Type).ToList();
        }
        var kind = EmployeeWarnings.Pick(hardSignals, evidence);
        _ = Task.Run(async () =>
        {
            try
            {
                if (await warner.WarnEmployeeAsync(session.Id, kind))
                {
                    // how long after the caller's sentence ended the employee started hearing the warning
                    int? delayMs = trigger?.SpeechEndedAt is { } ended ? (int)(DateTime.UtcNow - ended).TotalMilliseconds : null;
                    lock (session)
                    {
                        session.Warnings.Add(new EmployeeWarningRecord(kind, delayMs, DateTime.UtcNow));
                    }
                    _logger.LogInformation("Employee warned ({Kind}) {Delay} ms after the caller's sentence ended.",
                        kind, delayMs?.ToString() ?? "?");
                    await _notifier.NotifyEmployeeWarnedAsync(session.Id, kind, delayMs);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Employee voice warning failed: {Error}", ex.Message);
            }
        });
    }

    public static string SpeakerOf(string? speaker) =>
        string.Equals(speaker?.Trim(), "EMPLOYEE", StringComparison.OrdinalIgnoreCase) ? "EMPLOYEE" : "CALLER";

    public async Task<CallSession> StartCallAsync(string externalCallId, string callerEndpoint, string calleeEndpoint,
        string? callerLine = null)
    {
        var session = new CallSession
        {
            ExternalCallId = externalCallId,
            CallerEndpoint = callerEndpoint,
            CalleeEndpoint = calleeEndpoint,
            CallerLine = callerLine,
            Status = CallStatus.Analyzing
        };
        _active[session.Id] = session;
        await _notifier.NotifyCallStartedAsync(session);
        return session;
    }

    public CallSession? Get(Guid sessionId) => _active.TryGetValue(sessionId, out var s) ? s : null;

    public bool IsActive(Guid sessionId) => _active.ContainsKey(sessionId);

    public async Task EndCallAsync(Guid sessionId)
    {
        if (!_active.TryRemove(sessionId, out var session))
        {
            return;
        }
        lock (session)
        {
            session.Status = CallStatus.Ended;
            session.EndedAt = DateTime.UtcNow;
        }
        var voiceScore = _voice.TryRemove(sessionId, out var tracker) ? tracker.CallScore : null;
        _pending.TryRemove(sessionId, out _);
        if (_active.IsEmpty)
        {
            _finalizedUtterances.Clear(); // only needed while a call's late live results can still arrive
            _liveText.Clear();
        }
        _callLog?.Save(session, voiceScore);
        await _notifier.NotifyCallEndedAsync(sessionId);
        _ = Analyst.EndCallAsync(sessionId).ContinueWith(
            t => _logger.LogDebug("Analyst end-call failed: {Error}", t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// Scores one caller sentence for a synthetic voice, in the background (never delays the transcript).
    /// Once the call-level score (<see cref="VoiceSpoofTracker"/>) is suspicious, it becomes VoiceSpoof evidence:
    /// the risk engine adds at most 30 points for it, so a voice score alone never raises a critical alert.
    /// </summary>
    public void AnalyzeVoiceInBackground(CallSession session, byte[] pcm16le)
    {
        if (AntiSpoof is MockAntiSpoofClient)
        {
            return; // no detector configured: show nothing rather than a made-up score
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await AnalyzeVoiceAsync(session, pcm16le);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Voice anti-spoofing failed for call {Session}: {Error}", session.Id, ex.Message);
            }
        });
    }

    public async Task AnalyzeVoiceAsync(CallSession session, byte[] pcm16le)
    {
        var result = await AntiSpoof.AnalyzeVoiceAsync(session.Id, Guid.NewGuid(), pcm16le);
        var tracker = _voice.GetOrAdd(session.Id, _ => new VoiceSpoofTracker());
        tracker.Add(result.SpoofProbability, result.QualityScore);
        _logger.LogInformation("Caller voice: spoof {Spoof:F2} (sentence {Count}), call score {Score}",
            result.SpoofProbability, tracker.Count, tracker.CallScore?.ToString("F2") ?? "-");
        await _notifier.NotifyVoiceUpdatedAsync(session.Id, new VoiceUpdate(
            result.SpoofProbability, tracker.CallScore, tracker.Count, tracker.IsSuspicious, result.ModelVersion));
        if (!tracker.IsSuspicious || tracker.CallScore is not { } score)
        {
            return;
        }

        Evidence? added = null;
        RiskResult fused;
        lock (session)
        {
            var existing = session.EvidenceList.FirstOrDefault(e => e.Type == EvidenceType.VoiceSpoof);
            if (existing != null)
            {
                if (score <= existing.Confidence + 0.05f)
                {
                    return; // already reported at this level
                }
                existing.Confidence = score;
            }
            else
            {
                added = new Evidence
                {
                    CallSessionId = session.Id,
                    Type = EvidenceType.VoiceSpoof,
                    Confidence = score,
                    Source = result.ModelVersion,
                    ModelVersion = result.ModelVersion,
                    PayloadJson = $"{{\"sentences\":{tracker.Count}}}"
                };
                session.EvidenceList.Add(added);
            }
            var rules = _riskEngine.Calculate(session.EvidenceList.ToList(), session.CurrentStage);
            fused = RiskFusion.Fuse(rules, session.AnalystRisk, session.CurrentStage, session.RequestFloor);
            session.CurrentRisk = fused.Score;
        }
        _logger.LogWarning("Caller voice suspected synthetic in call {Session} (score {Score:F2} over {Count} sentences)",
            session.Id, score, tracker.Count);
        if (added != null)
        {
            await _notifier.NotifyTacticDetectedAsync(session.Id, added);
        }
        await _notifier.NotifyRiskUpdatedAsync(session.Id, fused);
    }

    public void QueueUtterance(Guid sessionId, string utteranceId, DateTime speechEndedAtUtc) =>
        _pending.GetOrAdd(sessionId, _ => new ConcurrentDictionary<string, DateTime>())[utteranceId] = speechEndedAtUtc;

    public void CompleteUtterance(Guid sessionId, string utteranceId)
    {
        if (_pending.TryGetValue(sessionId, out var pending))
        {
            pending.TryRemove(utteranceId, out _);
        }
    }

    /// <summary>
    /// Each side of the call is transcribed on its own, so a short reply can be ready before the longer sentence
    /// spoken just before it. Holds a finished sentence back (at most <paramref name="timeout"/>) until every sentence
    /// that ended earlier has been added to the transcript, so the transcript and the analyst see them in order.
    /// </summary>
    public async Task WaitForEarlierUtterancesAsync(Guid sessionId, string utteranceId, DateTime speechEndedAtUtc, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && _pending.TryGetValue(sessionId, out var pending)
               && pending.Any(p => p.Key != utteranceId && p.Value < speechEndedAtUtc))
        {
            await Task.Delay(40);
        }
    }

    public void MarkFinalized(string? utteranceId)
    {
        if (!string.IsNullOrEmpty(utteranceId))
        {
            _finalizedUtterances[utteranceId] = 0;
        }
    }

    public bool IsFinalized(string? utteranceId) =>
        !string.IsNullOrEmpty(utteranceId) && _finalizedUtterances.ContainsKey(utteranceId);

    public Task<AsrResult> TranscribeAsync(CallSession session, byte[] audio, string audioFormat, CancellationToken ct) =>
        Asr.AnalyzeAudioAsync(session.Id, Guid.NewGuid(), audio, audioFormat, ct);

    /// <summary>Live words for the sentence being spoken; dropped if its final transcript already started.</summary>
    public async Task<bool> PushPartialAsync(CallSession session, string? utteranceId, string speaker, string text)
    {
        if (IsFinalized(utteranceId) || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var parts = _liveText.GetOrAdd(utteranceId ?? "", _ => new LiveTextStabilizer()).Update(text);
        if (IsFinalized(utteranceId))
        {
            _liveText.TryRemove(utteranceId ?? "", out _);
            return false;
        }
        await _notifier.NotifyTranscriptPartialAsync(session.Id, utteranceId ?? "", speaker,
            string.Join(" ", parts.Select(p => p.Text)), parts);
        return true;
    }

    public Task ClearPartialAsync(CallSession session, string? utteranceId, string speaker)
    {
        _liveText.TryRemove(utteranceId ?? "", out _);
        return _notifier.NotifyTranscriptPartialAsync(session.Id, utteranceId ?? "", speaker, "");
    }

    /// <summary>The sentence is finished: its live words are no longer needed.</summary>
    public void ForgetLiveText(string? utteranceId) => _liveText.TryRemove(utteranceId ?? "", out _);

    public async Task<TurnResult> AnalyzeSegmentAsync(CallSession session, TranscriptSegment segment)
    {
        lock (session)
        {
            segment.SequenceNo = session.TranscriptSegments.Count + 1;
            session.TranscriptSegments.Add(segment);
        }
        await _notifier.NotifyTranscriptFinalAsync(session.Id, segment);

        // Registered before the analyst starts, so even an instant answer is not missed.
        bool analystOn = Analyst is not DisabledAnalystClient;
        if (analystOn && segment.Speaker == "CALLER")
        {
            _analystAnswers[segment.Id] = new TaskCompletionSource<AnalystResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // AI call analyst (ADR-0005): judges the whole call in the background and pushes its result
        // over SignalR when it arrives, so a slow LLM never blocks this fast rule-based path.
        _ = Task.Run(() => RunAnalystAsync(session, segment));

        // Classify tactics - fast rules, caller turns only (tactics are what the caller does)
        var tactics = new List<TacticMatch>();
        if (segment.Speaker == "CALLER")
        {
            var nlpResult = await Nlp.AnalyzeTextAsync(session.Id, segment.Id, segment.Text);
            tactics = nlpResult.Tactics;
            foreach (var t in nlpResult.Tactics)
            {
                if (EvidenceTypeLabels.TryParse(t.Type, out var evType))
                {
                    var evidence = new Evidence
                    {
                        CallSessionId = session.Id,
                        TranscriptSegmentId = segment.Id,
                        Type = evType,
                        Confidence = t.Confidence,
                        Source = nlpResult.ModelVersion
                    };
                    AttackStage prev, newStage;
                    bool transitioned;
                    string trigger;
                    lock (session)
                    {
                        session.EvidenceList.Add(evidence);
                        prev = session.CurrentStage;
                        (newStage, transitioned, trigger) = _progressionEngine.ProcessEvidence(session.CurrentStage, evidence);
                        if (transitioned)
                        {
                            session.CurrentStage = newStage;
                        }
                    }
                    await _notifier.NotifyTacticDetectedAsync(session.Id, evidence);
                    if (transitioned)
                    {
                        await _notifier.NotifyStageChangedAsync(session.Id, prev, newStage, trigger);
                    }
                }
                else
                {
                    _logger.LogWarning("Ignoring unknown tactic label '{Label}' from {Model}", t.Type, nlpResult.ModelVersion);
                }
            }
        }

        // A rule match on a request that is wrong from anyone (a code, a password, remote control...). With the
        // analyst on, nobody is alerted yet: the analyst first checks it is a real request and not a negation,
        // a quote or advice ("never give anyone your code"). Without the analyst, the rules decide alone.
        bool forbiddenRequest = tactics.Any(t => EvidenceTypeLabels.TryParse(t.Type, out var type) && type is
            EvidenceType.OtpRequest or EvidenceType.CredentialRequest
            or EvidenceType.VerificationBypass or EvidenceType.RemoteAccess);
        // a transfer can be genuine: no floor, no alert; the employee is told to verify. With the analyst on, it
        // reports the PAYMENT signal and judges the whole call; without it, the rules ask for verification here.
        bool paymentRequest = tactics.Any(t => EvidenceTypeLabels.TryParse(t.Type, out var type) && type is EvidenceType.PaymentRequest);
        bool waitForAnalyst = forbiddenRequest && _analystAnswers.ContainsKey(segment.Id);

        RiskResult riskResult = waitForAnalyst
            ? await RescoreAsync(session)
            : await RaiseForbiddenRequestAsync(session, segment, forbiddenRequest, analystWarned: false);

        if (paymentRequest && !forbiddenRequest && !_analystAnswers.ContainsKey(segment.Id))
        {
            WarnEmployee(session, new[] { "PAYMENT/PAYMENT: rules" }, segment);
        }
        if (waitForAnalyst)
        {
            _ = Task.Run(() => ConfirmThenAlertAsync(session, segment));
        }
        else
        {
            _analystAnswers.TryRemove(segment.Id, out _);
        }

        return new TurnResult(session.Id, segment.Text, segment.Speaker, segment.ModelVersion, segment.Confidence,
            tactics, riskResult.Stage.ToString(), riskResult.Score, riskResult.Severity.ToString());
    }

    /// <summary>Recomputes and publishes the risk without raising anything (a rule match waiting for the analyst).</summary>
    private async Task<RiskResult> RescoreAsync(CallSession session)
    {
        RiskResult result;
        lock (session)
        {
            var rules = _riskEngine.Calculate(session.EvidenceList.ToList(), session.CurrentStage);
            result = RiskFusion.Fuse(rules, session.AnalystRisk, session.CurrentStage, session.RequestFloor);
            session.CurrentRisk = result.Score;
            session.PeakRisk = Math.Max(session.PeakRisk, result.Score);
        }
        await _notifier.NotifyRiskUpdatedAsync(session.Id, result);
        return result;
    }

    /// <summary>
    /// Waits for the analyst's verdict on a rule-matched sentence. A real request (or no answer in time, so a slow
    /// or failed analyst never silences a real attack) raises the floor, the alert and the warning; a negated,
    /// quoted or advice sentence raises nothing, because the analyst already took its evidence back.
    /// </summary>
    private async Task ConfirmThenAlertAsync(CallSession session, TranscriptSegment segment)
    {
        if (!_analystAnswers.TryGetValue(segment.Id, out var answer))
        {
            return;
        }
        try
        {
            var wait = TimeSpan.FromSeconds(_services.GetService<MlServicesOptions>()?.AnalystConfirmSeconds ?? 5);
            var finished = await Task.WhenAny(answer.Task, Task.Delay(wait));
            var result = finished == answer.Task ? answer.Task.Result : null;
            if (result != null && !result.RuleFlagValid)
            {
                _logger.LogInformation("Rule match on turn {Seq} cancelled by the analyst (not a real request); no alert.",
                    segment.SequenceNo);
                // the analyst may have answered before the rules added this sentence's evidence: take it back here too
                lock (session)
                {
                    session.EvidenceList.RemoveAll(e => e.TranscriptSegmentId == segment.Id);
                }
                await RescoreAsync(session);
                return;
            }
            if (result == null)
            {
                _logger.LogWarning("No analyst answer for turn {Seq} within {Seconds} s; alerting on the rules alone.",
                    segment.SequenceNo, wait.TotalSeconds);
            }
            // the analyst's own ALERT path already warned the employee for this turn
            await RaiseForbiddenRequestAsync(session, segment, true, analystWarned: result?.Level == "ALERT");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Confirming the rule match on turn {Seq} failed: {Error}", segment.SequenceNo, ex.Message);
        }
        finally
        {
            _analystAnswers.TryRemove(segment.Id, out _);
        }
    }

    /// <summary>Scores the turn; a forbidden request sets the floor, raises the rules alert and warns the employee.</summary>
    private async Task<RiskResult> RaiseForbiddenRequestAsync(CallSession session, TranscriptSegment segment,
        bool forbiddenRequest, bool analystWarned)
    {
        RiskResult riskResult;
        Alert? alert = null;
        lock (session)
        {
            if (forbiddenRequest)
            {
                session.RequestFloor = RiskFusion.ForbiddenRequestFloor;
            }
            var rules = _riskEngine.Calculate(session.EvidenceList.ToList(), session.CurrentStage);
            riskResult = RiskFusion.Fuse(rules, session.AnalystRisk, session.CurrentStage, session.RequestFloor);
            session.CurrentRisk = riskResult.Score;
            session.PeakRisk = Math.Max(session.PeakRisk, riskResult.Score);

            // One rules-based Critical alert per call (not one per utterance once the score is high)
            if (riskResult.Severity == RiskSeverity.Critical && rules.Score > 0 && !session.Alerts.Any(a => a.Title == RulesAlertTitle))
            {
                alert = new Alert
                {
                    CallSessionId = session.Id,
                    Severity = RiskSeverity.Critical,
                    Title = RulesAlertTitle,
                    Description = "The caller asked for something no legitimate caller asks for by phone."
                };
                session.Alerts.Add(alert);
            }
        }
        await _notifier.NotifyRiskUpdatedAsync(session.Id, riskResult);
        if (alert != null)
        {
            await _notifier.NotifyAlertRaisedAsync(session.Id, alert);
        }
        if ((alert != null || forbiddenRequest) && !analystWarned)
        {
            WarnEmployee(session, null, segment);
        }
        return riskResult;
    }

    private async Task RunAnalystAsync(CallSession session, TranscriptSegment segment)
    {
        try
        {
            var result = await Analyst.AnalyzeTurnAsync(session.Id, segment.Speaker, segment.Text, session.CallerLine,
                session.CallerEndpoint);
            if (result == null)
            {
                Answered(segment, null);
                return; // analyst disabled
            }

            RiskResult fused;
            AttackStage previousStage;
            bool stageAdvanced;
            Alert? alert = null;
            lock (session)
            {
                // still applied if the call ended while the LLM was thinking: a caller who asks for the
                // OTP and hangs up straight away must still be flagged on the dashboard
                previousStage = session.CurrentStage;
                stageAdvanced = RiskFusion.TryAdvanceStage(session.CurrentStage, result.Stage, out var next);
                session.CurrentStage = next;
                session.AnalystRisk = result.Risk;
                if (!result.RuleFlagValid)
                {
                    // the instant rule matched words that are not a real request (negated, quoted, advice):
                    // take back what that sentence added, unless another sentence still holds a real request
                    session.EvidenceList.RemoveAll(e => e.TranscriptSegmentId == segment.Id);
                    if (!session.EvidenceList.Any(e => e.Type is EvidenceType.OtpRequest or EvidenceType.CredentialRequest
                            or EvidenceType.VerificationBypass or EvidenceType.RemoteAccess))
                    {
                        session.RequestFloor = 0;
                    }
                }
                var rules = _riskEngine.Calculate(session.EvidenceList.ToList(), session.CurrentStage);
                fused = RiskFusion.Fuse(rules, session.AnalystRisk, session.CurrentStage, session.RequestFloor);
                session.CurrentRisk = fused.Score;
                session.PeakRisk = Math.Max(session.PeakRisk, fused.Score);

                if (result.Level == "ALERT" && !session.Alerts.Any(a => a.Title == AnalystAlertTitle))
                {
                    alert = new Alert
                    {
                        CallSessionId = session.Id,
                        Severity = RiskSeverity.Critical,
                        Title = AnalystAlertTitle,
                        Description = string.Join("\n", new[] { result.AlertAr, result.Strategy }.Where(x => !string.IsNullOrWhiteSpace(x)))
                    };
                    session.Alerts.Add(alert);
                }
            }
            // after the evidence update above, so a cancelled rule match is already taken back
            Answered(segment, result);

            await _notifier.NotifyAnalystUpdatedAsync(session.Id, result);
            if (stageAdvanced)
            {
                await _notifier.NotifyStageChangedAsync(session.Id, previousStage, fused.Stage, "AI_CALL_ANALYST");
            }
            await _notifier.NotifyRiskUpdatedAsync(session.Id, fused);
            if (alert != null)
            {
                await _notifier.NotifyAlertRaisedAsync(session.Id, alert);
            }
            if (result.Level == "ALERT")
            {
                // every ALERT turn: a new, more specific request (e.g. the OTP after a general alert) gets
                // its own warning; the warner plays each kind once and caps warnings per call
                WarnEmployee(session, result.HardSignals, segment);
            }
            else if (result.HardSignals.Any(h => h.StartsWith("IMPERSONATION", StringComparison.OrdinalIgnoreCase)
                         || h.StartsWith("PAYMENT", StringComparison.OrdinalIgnoreCase)))
            {
                // "verify first" facts (an internal claim on an outside line, a transfer request): not a scam
                // verdict, but the employee is told to verify
                WarnEmployee(session, result.HardSignals, segment);
            }
        }
        catch (Exception ex)
        {
            // The rules already scored this turn; the analyst is an addition, never a dependency.
            _logger.LogWarning("AI call analyst failed for turn {Seq}: {Error}", segment.SequenceNo, ex.Message);
            Answered(segment, null);
        }
    }

    /// <summary>Hands the analyst's verdict to a rule match waiting on it (null = no usable answer).</summary>
    private void Answered(TranscriptSegment segment, AnalystResult? result)
    {
        if (_analystAnswers.TryGetValue(segment.Id, out var answer))
        {
            answer.TrySetResult(result);
        }
    }
}
