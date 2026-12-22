package tronrunner

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"time"

	"github.com/umbra-yurei/tron-runner-sdk/packages/go/generated"
)

// MaxJobDeclarations is the most job declarations one runner announces. Tron rejects a larger
// announcement as a whole, so Handle refuses the declaration that would exceed it.
const MaxJobDeclarations = 128

// DeclarationsNotSupported is logged once per runner, as a warning, when the Tron it connects to
// does not take job declarations. The handlers are still announced and served.
const DeclarationsNotSupported = "declarations not supported by this server"

// Response excerpts are a webhook-job setting runner jobs never use; Tron still validates the
// value, so the SDK sends Tron's own default.
const unusedResponseExcerptMaxBytes = 512

const logPrefix = "tron-runner: "

// ErrTooManyJobDeclarations is returned by Handle when the runner already declares MaxJobDeclarations jobs.
var ErrTooManyJobDeclarations = fmt.Errorf("tronrunner: a runner declares at most %d jobs", MaxJobDeclarations)

// JobDeclaration is a scheduled job declared beside the handler that runs it; pass it to Handle
// with WithJob.
//
// Tron creates the job when the runner announces, keeps it matching the declaration on every
// reconnect, and marks it as managed by code. Name is unique among the runner's declarations;
// Cron has a seconds field ("0 30 5 * * *"). Every setting left at its zero value takes Tron's
// default for a declared job: UTC, overlapping runs allowed, no retries, one runner per run, a
// missed run skipped, Tron's delivery timeout and lateness threshold, and the notification
// settings the job already has. Durations are sent as whole seconds.
type JobDeclaration struct {
	Name string
	Cron string
	// TimeZone is the IANA time-zone name the cron expression is read in, such as "Europe/Stockholm".
	TimeZone string
	// Overlap is what to do when an occurrence is due while an earlier run is still active.
	Overlap generated.OverlapPolicy
	Retries *Retries
	// MissedRun is what to do when no runner is online at a scheduled time: SkipMissedRuns or DeferMissedRuns.
	MissedRun *MissedRun
	// Delivery is how many connected runners each run goes to: DeliverToOneRunner,
	// DeliverToEveryConnected, DeliverToAtMost or DeliverToAtLeast.
	Delivery *DeliveryMode
	// DeliveryTimeout is how long a runner has to accept a delivery before it counts as failed to deliver.
	DeliveryTimeout time.Duration
	// LatenessThreshold is how long after the scheduled time a result counts as late.
	LatenessThreshold time.Duration
	// MissGrace is how long a missed start may still be dispatched, within the scheduler's window.
	MissGrace     time.Duration
	Notifications *Notifications
}

// Retries is a declared job's retry policy: attempts per run, the wait between them, and which
// runner failures are retried.
//
// MaxAttempts counts the first attempt. The first wait is InitialWait and grows by Backoff up to
// MaxWait. No failure is retried unless named: OnErr (the handler returned Err), OnAcceptTimeout
// (a delivery was not accepted in time), OnDisconnect (the runner disconnected mid-run). Tron
// bounds every number; a value outside its bounds refuses the declaration as setting_out_of_range.
type Retries struct {
	MaxAttempts     int
	Backoff         generated.RetryBackoff
	InitialWait     time.Duration
	MaxWait         time.Duration
	OnErr           bool
	OnAcceptTimeout bool
	OnDisconnect    bool
}

// MissedRun is what Tron does with a run due while no runner is online. Make one with
// SkipMissedRuns or DeferMissedRuns.
type MissedRun struct {
	policy generated.Policy
	limit  int64
}

// SkipMissedRuns skips a run no runner was online for.
func SkipMissedRuns() *MissedRun { return &MissedRun{policy: generated.PolicySkip} }

// DeferMissedRuns holds up to limit missed runs and pushes them once a runner comes online.
func DeferMissedRuns(limit int) *MissedRun {
	return &MissedRun{policy: generated.DeferredUntilRunner, limit: int64(limit)}
}

// DeliveryMode is how many connected runners each run goes to. Make one with DeliverToOneRunner,
// DeliverToEveryConnected, DeliverToAtMost or DeliverToAtLeast.
type DeliveryMode struct {
	mode  generated.Mode
	count int64
}

// DeliverToOneRunner sends each run to one connected runner.
func DeliverToOneRunner() *DeliveryMode { return &DeliveryMode{mode: generated.OneRunner} }

// DeliverToEveryConnected sends each run to every connected runner; the run succeeds once
// minimumSuccessCount of them report Ok, or all of them when it is 0.
func DeliverToEveryConnected(minimumSuccessCount int) *DeliveryMode {
	return &DeliveryMode{mode: generated.EveryConnected, count: int64(minimumSuccessCount)}
}

// DeliverToAtMost sends each run to at most count connected runners.
func DeliverToAtMost(count int) *DeliveryMode {
	return &DeliveryMode{mode: generated.AdvancedAtMost, count: int64(count)}
}

// DeliverToAtLeast sends each run to at least count connected runners.
func DeliverToAtLeast(count int) *DeliveryMode {
	return &DeliveryMode{mode: generated.AdvancedAtLeast, count: int64(count)}
}

// Notifications are which run outcomes notify and, while a failure, miss or late condition
// persists, how often to repeat the notification (zero: notify once). Who is notified is set on
// the job in Tron, never by the declaration.
type Notifications struct {
	Events           []generated.NotificationEvent
	ReminderInterval time.Duration
}

// HandleOption adds to a handler registered with Handle.
type HandleOption func(*handleOptions)

type handleOptions struct {
	job *JobDeclaration
}

// WithJob declares the scheduled job that runs this handler. The declarations are announced on
// every connection and Tron creates or updates each as a job managed by code; what it did with
// each is logged (Config.Logger) and passed to Hooks.OnJobDeclared. A refused declaration changes
// no job and never stops the runner or its other handlers.
func WithJob(job JobDeclaration) HandleOption {
	return func(o *handleOptions) { o.job = &job }
}

// JobDeclared is Tron's answer to one job declaration, on every connection: status applied,
// unchanged, refused (with a typed Reason) or conflict (with the declaration the job follows).
type JobDeclared = generated.JobDeclarationResult

// wireSeconds converts a declared duration to the whole seconds the wire carries; zero is omitted.
func wireSeconds(field string, d time.Duration) (*int64, error) {
	if d == 0 {
		return nil, nil
	}
	if d < 0 || d%time.Second != 0 {
		return nil, fmt.Errorf("tronrunner: %s %v is not a positive whole number of seconds", field, d)
	}
	seconds := int64(d / time.Second)
	return &seconds, nil
}

// wire is the protocol declaration of job for the handler registered under handlerKey. Settings
// left at their zero value are omitted.
func (job JobDeclaration) wire(handlerKey string) (generated.JobDeclaration, error) {
	cron := job.Cron
	out := generated.JobDeclaration{Name: job.Name, HandlerKey: handlerKey, Cron: &cron}
	if job.TimeZone != "" {
		zone := job.TimeZone
		out.TimeZone = &zone
	}
	if job.Overlap != "" {
		overlap := job.Overlap
		out.OverlapPolicy = &overlap
	}
	var err error
	seconds := func(field string, d time.Duration) *int64 {
		value, fieldErr := wireSeconds(field, d)
		err = errors.Join(err, fieldErr)
		return value
	}
	out.DeliveryTimeoutSeconds = seconds("DeliveryTimeout", job.DeliveryTimeout)
	out.LatenessThresholdSeconds = seconds("LatenessThreshold", job.LatenessThreshold)
	out.MissGraceSeconds = seconds("MissGrace", job.MissGrace)
	if retries := job.Retries; retries != nil {
		initial := seconds("Retries.InitialWait", retries.InitialWait)
		maximum := seconds("Retries.MaxWait", retries.MaxWait)
		policy := generated.RetryPolicy{
			MaxAttempts:     int64(retries.MaxAttempts),
			Backoff:         retries.Backoff,
			OnErr:           retries.OnErr,
			OnAcceptTimeout: retries.OnAcceptTimeout,
			OnDisconnect:    retries.OnDisconnect,
			// Webhook-only failures stay false: Tron refuses a runner job's policy that names any of them.
			ResponseExcerptMaxBytes: unusedResponseExcerptMaxBytes,
		}
		if initial != nil {
			policy.BackoffSeconds = *initial
		}
		if maximum != nil {
			policy.MaxBackoffSeconds = *maximum
		}
		out.RetryPolicy = &policy
	}
	if missed := job.MissedRun; missed != nil {
		out.MissedRun = &generated.MissedRunClass{Policy: missed.policy}
		if missed.policy == generated.DeferredUntilRunner {
			limit := missed.limit
			out.MissedRun.Limit = &limit
		}
	}
	if delivery := job.Delivery; delivery != nil {
		out.DeliveryMode = &generated.DeliveryModeClass{Mode: delivery.mode}
		count := delivery.count
		switch delivery.mode {
		case generated.EveryConnected:
			if count != 0 {
				out.DeliveryMode.MinimumSuccessCount = &count
			}
		case generated.AdvancedAtMost, generated.AdvancedAtLeast:
			out.DeliveryMode.Count = &count
		}
	}
	if notifications := job.Notifications; notifications != nil {
		events := append([]generated.NotificationEvent{}, notifications.Events...)
		out.Notifications = &generated.JobDeclarationNotifications{
			Events:                  events,
			ReminderIntervalSeconds: seconds("Notifications.ReminderInterval", notifications.ReminderInterval),
		}
	}
	if err != nil {
		return generated.JobDeclaration{}, fmt.Errorf("tronrunner: job %q: %w", job.Name, err)
	}
	return out, nil
}

// logDeclared logs what Tron did with one declaration: applied at info, unchanged at debug, a
// refusal or conflict as a warning with its typed reason.
func logDeclared(logger *slog.Logger, result JobDeclared) {
	ctx := context.Background()
	outcome := result.Outcome
	attrs := []slog.Attr{slog.String("job", result.Name), slog.String("status", string(outcome.Status))}
	if outcome.JobID != nil {
		attrs = append(attrs, slog.String("job_id", *outcome.JobID))
	}
	switch outcome.Status {
	case generated.Applied:
		logger.LogAttrs(ctx, slog.LevelInfo, logPrefix+"declared job applied", attrs...)
	case generated.Unchanged:
		logger.LogAttrs(ctx, slog.LevelDebug, logPrefix+"declared job unchanged", attrs...)
	case generated.Refused:
		if outcome.Reason != nil {
			attrs = append(attrs, slog.String("reason", string(*outcome.Reason)))
		}
		logger.LogAttrs(ctx, slog.LevelWarn, logPrefix+"declared job refused", attrs...)
	case generated.Conflict:
		if conflict := outcome.Conflict; conflict != nil {
			attrs = append(attrs, slog.String("pinned_hash", conflict.Pinned.DeclarationHash))
			if conflict.Pinned.SDKVersion != nil {
				attrs = append(attrs, slog.String("pinned_sdk_version", *conflict.Pinned.SDKVersion))
			}
			if conflict.Pinned.RunnerVersion != nil {
				attrs = append(attrs, slog.String("pinned_runner_version", *conflict.Pinned.RunnerVersion))
			}
		}
		logger.LogAttrs(ctx, slog.LevelWarn, logPrefix+"declared job conflicts with another live declaration; the job keeps following the pinned one", attrs...)
	default:
		logger.LogAttrs(ctx, slog.LevelWarn, logPrefix+"declared job answered with an unknown status", attrs...)
	}
}
