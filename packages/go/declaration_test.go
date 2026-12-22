package tronrunner

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"log/slog"
	"reflect"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/coder/websocket"
	"github.com/umbra-yurei/tron-runner-sdk/packages/go/generated"
)

// syncBuffer is a log destination the runner's goroutines and the test can share.
type syncBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *syncBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *syncBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}

func debugLogger(out *syncBuffer) *slog.Logger {
	return slog.New(slog.NewTextHandler(out, &slog.HandlerOptions{Level: slog.LevelDebug}))
}

// handshakeTron authenticates the runner, then calls answer with each announce frame it sends,
// decoded with the generated bindings, until answer reports the connection announced. It returns
// the announce frames.
func handshakeTron(ctx context.Context, ws *websocket.Conn, answer func(announce generated.AnnounceFrame) (reply interface{ Marshal() ([]byte, error) }, announced bool)) ([]generated.AnnounceFrame, error) {
	if _, err := readAuthenticateFrame(ctx, ws); err != nil {
		return nil, err
	}
	authenticated := generated.AuthenticatedFrame{SessionID: "session-1", Type: generated.TypeAuthenticated, WorkerAPIKeyID: "key-1"}
	if err := sendFrame(ctx, ws, &authenticated); err != nil {
		return nil, err
	}
	var sent []generated.AnnounceFrame
	for {
		announce, err := readAnnounceFrame(ctx, ws)
		if err != nil {
			return sent, err
		}
		sent = append(sent, *announce)
		reply, announced := answer(*announce)
		if err := sendFrame(ctx, ws, reply); err != nil {
			return sent, err
		}
		if announced {
			return sent, nil
		}
	}
}

func answerEach(announce generated.AnnounceFrame, outcome func(generated.JobDeclaration) generated.JobDeclarationOutcome) *generated.AnnouncedFrame {
	results := make([]generated.JobDeclarationResult, 0, len(announce.Announcement.Jobs))
	for _, job := range announce.Announcement.Jobs {
		results = append(results, generated.JobDeclarationResult{Name: job.Name, Outcome: outcome(job)})
	}
	return &generated.AnnouncedFrame{Jobs: results, Type: generated.TypeAnnounced}
}

func TestJobDeclarationWireCarriesEverySetting(t *testing.T) {
	job := JobDeclaration{
		Name:              "nightly",
		Cron:              "0 30 5 * * *",
		TimeZone:          "Europe/Stockholm",
		Overlap:           generated.QueueOne,
		Retries:           &Retries{MaxAttempts: 3, Backoff: generated.Exponential, InitialWait: 10 * time.Second, MaxWait: time.Minute, OnErr: true, OnDisconnect: true},
		MissedRun:         DeferMissedRuns(2),
		Delivery:          DeliverToAtLeast(2),
		DeliveryTimeout:   45 * time.Second,
		LatenessThreshold: 5 * time.Minute,
		MissGrace:         30 * time.Second,
		Notifications:     &Notifications{Events: []generated.NotificationEvent{generated.Failed, generated.Missed}, ReminderInterval: time.Hour},
	}
	wire, err := job.wire("send-report")
	if err != nil {
		t.Fatalf("wire: %v", err)
	}
	got := roundTrip(t, wire)
	cron, zone, overlap := "0 30 5 * * *", "Europe/Stockholm", generated.QueueOne
	limit, count := int64(2), int64(2)
	deliveryTimeout, lateness, grace, reminder := int64(45), int64(300), int64(30), int64(3600)
	want := generated.JobDeclaration{
		Name:                     "nightly",
		HandlerKey:               "send-report",
		Cron:                     &cron,
		TimeZone:                 &zone,
		OverlapPolicy:            &overlap,
		DeliveryTimeoutSeconds:   &deliveryTimeout,
		LatenessThresholdSeconds: &lateness,
		MissGraceSeconds:         &grace,
		MissedRun:                &generated.MissedRunClass{Policy: generated.DeferredUntilRunner, Limit: &limit},
		DeliveryMode:             &generated.DeliveryModeClass{Mode: generated.AdvancedAtLeast, Count: &count},
		Notifications: &generated.JobDeclarationNotifications{
			Events:                  []generated.NotificationEvent{generated.Failed, generated.Missed},
			ReminderIntervalSeconds: &reminder,
		},
		RetryPolicy: &generated.RetryPolicy{
			MaxAttempts: 3, Backoff: generated.Exponential, BackoffSeconds: 10, MaxBackoffSeconds: 60,
			OnErr: true, OnDisconnect: true,
			// Webhook-only settings stay off; the excerpt size is Tron's default, which it validates.
			ResponseExcerptMaxBytes: unusedResponseExcerptMaxBytes,
		},
	}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("wire declaration\n got %s\nwant %s", describe(got), describe(want))
	}
}

// roundTrip sends a declaration through the generated encoder and decoder, as Tron reads it.
func roundTrip(t *testing.T, wire generated.JobDeclaration) generated.JobDeclaration {
	t.Helper()
	data, err := wire.Marshal()
	if err != nil {
		t.Fatalf("marshal: %v", err)
	}
	decoded, err := generated.UnmarshalJobDeclaration(data)
	if err != nil {
		t.Fatalf("unmarshal: %v", err)
	}
	return decoded
}

func describe(job generated.JobDeclaration) string {
	data, err := job.Marshal()
	if err != nil {
		return err.Error()
	}
	return string(data)
}

func TestJobDeclarationWireOmitsSettingsLeftOut(t *testing.T) {
	wire, err := JobDeclaration{Name: "minimal", Cron: "0 * * * * *"}.wire("key")
	if err != nil {
		t.Fatalf("wire: %v", err)
	}
	cron := "0 * * * * *"
	want := generated.JobDeclaration{Name: "minimal", HandlerKey: "key", Cron: &cron}
	if got := roundTrip(t, wire); !reflect.DeepEqual(got, want) {
		t.Fatalf("minimal declaration on the wire: got %s, want every optional setting omitted", describe(got))
	}
	for name, delivery := range map[string]*DeliveryMode{"every connected, all": DeliverToEveryConnected(0), "one runner": DeliverToOneRunner()} {
		wire, err := JobDeclaration{Name: "n", Cron: "0 * * * * *", Delivery: delivery, MissedRun: SkipMissedRuns()}.wire("key")
		if err != nil {
			t.Fatalf("%s: %v", name, err)
		}
		if wire.DeliveryMode.Count != nil || wire.DeliveryMode.MinimumSuccessCount != nil || wire.MissedRun.Limit != nil {
			t.Fatalf("%s: a count or limit was sent for a mode that takes none: %+v %+v", name, wire.DeliveryMode, wire.MissedRun)
		}
	}
}

func TestHandleRefusesDurationsThatAreNotWholeSeconds(t *testing.T) {
	r, err := New(makeRunnerConfig(t, "http://127.0.0.1:1"))
	if err != nil {
		t.Fatalf("New: %v", err)
	}
	handler := func(context.Context, Delivery) Outcome { return Ok("") }
	for name, job := range map[string]JobDeclaration{
		"fractional": {Name: "a", Cron: "0 * * * * *", DeliveryTimeout: 1500 * time.Millisecond},
		"negative":   {Name: "b", Cron: "0 * * * * *", Retries: &Retries{MaxAttempts: 2, Backoff: generated.Fixed, InitialWait: -time.Second}},
	} {
		if err := r.Handle("key-"+name, handler, WithJob(job)); err == nil {
			t.Fatalf("%s: Handle accepted a duration that is not a positive whole number of seconds", name)
		}
	}
	if err := r.Handle("key-fractional", handler); err != nil {
		t.Fatalf("a refused declaration still registered its handler: %v", err)
	}
}

func TestHandleRefusesMoreThanMaxJobDeclarations(t *testing.T) {
	r, err := New(makeRunnerConfig(t, "http://127.0.0.1:1"))
	if err != nil {
		t.Fatalf("New: %v", err)
	}
	handler := func(context.Context, Delivery) Outcome { return Ok("") }
	for i := range MaxJobDeclarations {
		key := fmt.Sprintf("key-%d", i)
		if err := r.Handle(key, handler, WithJob(JobDeclaration{Name: key, Cron: "0 * * * * *"})); err != nil {
			t.Fatalf("declaration %d: %v", i, err)
		}
	}
	err = r.Handle("one-too-many", handler, WithJob(JobDeclaration{Name: "one-too-many", Cron: "0 * * * * *"}))
	if !errors.Is(err, ErrTooManyJobDeclarations) {
		t.Fatalf("declaration %d: got %v, want ErrTooManyJobDeclarations", MaxJobDeclarations+1, err)
	}
}

func TestRunnerWithoutDeclarationsAnnouncesNoJobs(t *testing.T) {
	announces := make(chan generated.AnnounceFrame, 1)
	tron := newFakeTron(t, func(ctx context.Context, ws *websocket.Conn) error {
		sent, err := handshakeTron(ctx, ws, func(generated.AnnounceFrame) (interface{ Marshal() ([]byte, error) }, bool) {
			return &generated.AnnouncedFrame{Type: generated.TypeAnnounced}, true
		})
		announces <- sent[0]
		if err != nil {
			return err
		}
		_, _, err = ws.Read(ctx)
		return err
	})
	out := &syncBuffer{}
	cfg := makeRunnerConfig(t, tron.URL)
	cfg.Logger = debugLogger(out)
	r, _ := New(cfg)
	_ = r.Handle("plain", func(context.Context, Delivery) Outcome { return Ok("") })
	if err := r.Connect(context.Background()); err != nil {
		t.Fatalf("Connect: %v", err)
	}
	if announce := <-announces; announce.Announcement.Jobs != nil {
		t.Fatalf("a runner declaring nothing sent jobs: %+v", announce.Announcement.Jobs)
	}
	_ = r.Stop(context.Background())
	if out.String() != "" {
		t.Fatalf("a runner declaring nothing logged: %s", out.String())
	}
}

func TestRunnerAnnouncesDeclarationsAndLogsEachResult(t *testing.T) {
	announces := make(chan generated.AnnounceFrame, 1)
	reports := make(chan *generated.ReportFrame, 1)
	tron := newFakeTron(t, func(ctx context.Context, ws *websocket.Conn) error {
		_, err := handshakeTron(ctx, ws, func(announce generated.AnnounceFrame) (interface{ Marshal() ([]byte, error) }, bool) {
			announces <- announce
			return answerEach(announce, func(job generated.JobDeclaration) generated.JobDeclarationOutcome {
				id := "job-" + job.Name
				switch job.Name {
				case "bad-cron":
					reason := generated.InvalidCron
					return generated.JobDeclarationOutcome{Status: generated.Refused, Reason: &reason}
				case "same":
					return generated.JobDeclarationOutcome{Status: generated.Unchanged, JobID: &id}
				case "rolling":
					sdk := "0.2.0"
					return generated.JobDeclarationOutcome{Status: generated.Conflict, JobID: &id, Conflict: &generated.JobDeclarationConflict{
						Pinned: generated.DeclaredVersion{DeclarationHash: "hash-old", SDKVersion: &sdk},
						Others: []generated.DeclaredVersion{{DeclarationHash: "hash-new"}},
					}}
				}
				return generated.JobDeclarationOutcome{Status: generated.Applied, JobID: &id}
			}), true
		})
		if err != nil {
			return err
		}
		// The refused declaration's handler is still served.
		work := generated.WorkFrame{
			AcceptDeadline: time.Now().Add(time.Minute).UTC().Format(time.RFC3339), DeliveryID: "delivery-1", HandlerKey: "c-refused",
			JobID: "hand-made", JobName: "hand-made", RunID: "run-1", ScheduledFor: time.Now().UTC().Format(time.RFC3339), Type: generated.TypeWork,
		}
		if err := sendFrame(ctx, ws, &work); err != nil {
			return err
		}
		if _, err := readAcceptFrame(ctx, ws); err != nil {
			return err
		}
		if err := sendFrame(ctx, ws, &generated.AcceptedFrame{DeliveryID: "delivery-1", Secret: "s", Type: generated.TypeAccepted}); err != nil {
			return err
		}
		report, err := readReportFrame(ctx, ws)
		if err != nil {
			return err
		}
		reports <- report
		if err := sendFrame(ctx, ws, &generated.ReportRecordedFrame{DeliveryID: "delivery-1", Type: generated.TypeReportRecorded}); err != nil {
			return err
		}
		_, _, err = ws.Read(ctx)
		return err
	})

	out := &syncBuffer{}
	var mu sync.Mutex
	var declared []JobDeclared
	cfg := makeRunnerConfig(t, tron.URL)
	cfg.Logger = debugLogger(out)
	cfg.Hooks.OnJobDeclared = func(result JobDeclared) {
		mu.Lock()
		declared = append(declared, result)
		mu.Unlock()
	}
	r, _ := New(cfg)
	handler := func(_ context.Context, d Delivery) Outcome { return Ok("served " + d.JobName) }
	for key, job := range map[string]JobDeclaration{
		"a-applied":   {Name: "applied", Cron: "0 30 5 * * *", TimeZone: "Europe/Stockholm"},
		"b-unchanged": {Name: "same", Cron: "0 * * * * *"},
		"c-refused":   {Name: "bad-cron", Cron: "not a cron"},
		"d-conflict":  {Name: "rolling", Cron: "0 0 * * * *"},
	} {
		if err := r.Handle(key, handler, WithJob(job)); err != nil {
			t.Fatalf("Handle %s: %v", key, err)
		}
	}
	if err := r.Handle("e-undeclared", handler); err != nil {
		t.Fatalf("Handle: %v", err)
	}
	if err := r.Connect(context.Background()); err != nil {
		t.Fatalf("Connect: %v", err)
	}

	announce := <-announces
	var names, keys []string
	for _, job := range announce.Announcement.Jobs {
		names = append(names, job.Name)
		keys = append(keys, job.HandlerKey)
	}
	if strings.Join(names, ",") != "applied,same,bad-cron,rolling" || strings.Join(keys, ",") != "a-applied,b-unchanged,c-refused,d-conflict" {
		t.Fatalf("announced jobs %v for handler keys %v, want one per declaration in handler-key order", names, keys)
	}
	if len(announce.Announcement.HandlerKeys) != 5 {
		t.Fatalf("announced handler keys %v, want all five", announce.Announcement.HandlerKeys)
	}

	select {
	case report := <-reports:
		if report.Outcome.Ok == nil || *report.Outcome.Ok != "served hand-made" {
			t.Fatalf("the refused declaration's handler reported %+v", report.Outcome)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("the refused declaration's handler was not served")
	}
	eventually(t, "every declaration result", func() bool { mu.Lock(); defer mu.Unlock(); return len(declared) == 4 })
	_ = r.Stop(context.Background())

	mu.Lock()
	if declared[2].Name != "bad-cron" || declared[2].Outcome.Status != generated.Refused || *declared[2].Outcome.Reason != generated.InvalidCron {
		t.Fatalf("OnJobDeclared got %+v for the refused declaration", declared[2])
	}
	mu.Unlock()
	logs := out.String()
	for _, line := range []string{
		`level=INFO msg="tron-runner: declared job applied" job=applied status=applied job_id=job-applied`,
		`level=DEBUG msg="tron-runner: declared job unchanged" job=same status=unchanged job_id=job-same`,
		`level=WARN msg="tron-runner: declared job refused" job=bad-cron status=refused reason=invalid_cron`,
		`job=rolling status=conflict job_id=job-rolling pinned_hash=hash-old pinned_sdk_version=0.2.0`,
	} {
		if !strings.Contains(logs, line) {
			t.Errorf("log lacks %q:\n%s", line, logs)
		}
	}
}

// A Tron without declaration support cannot decode `jobs` and answers malformed_message; the
// runner announces again without them, serves its handlers, and says so once per runner.
func TestRunnerFallsBackOnATronWithoutDeclarations(t *testing.T) {
	var mu sync.Mutex
	var connections [][]generated.AnnounceFrame
	tron := newFakeTron(t, func(ctx context.Context, ws *websocket.Conn) error {
		var sent []generated.AnnounceFrame
		_, err := handshakeTron(ctx, ws, func(announce generated.AnnounceFrame) (interface{ Marshal() ([]byte, error) }, bool) {
			sent = append(sent, announce)
			if len(announce.Announcement.Jobs) > 0 {
				return &generated.ProtocolErrorFrame{Reason: generated.MalformedMessage, Type: generated.TypeProtocolError}, false
			}
			return &generated.AnnouncedFrame{Type: generated.TypeAnnounced}, true
		})
		mu.Lock()
		connections = append(connections, sent)
		count := len(connections)
		mu.Unlock()
		if err != nil {
			return err
		}
		if count == 1 {
			return nil // drop the first connection so the runner reconnects
		}
		_, _, err = ws.Read(ctx)
		return err
	})
	out := &syncBuffer{}
	var connected sync.WaitGroup
	connected.Add(2)
	cfg := makeRunnerConfig(t, tron.URL)
	cfg.Logger = debugLogger(out)
	cfg.Hooks.OnConnected = func(Session) { connected.Done() }
	cfg.Hooks.OnJobDeclared = func(result JobDeclared) {
		t.Errorf("OnJobDeclared called by a Tron that takes no declarations: %+v", result)
	}
	r, _ := New(cfg)
	_ = r.Handle("declares", func(context.Context, Delivery) Outcome { return Ok("") }, WithJob(JobDeclaration{Name: "nightly", Cron: "0 0 3 * * *"}))
	if err := r.Connect(context.Background()); err != nil {
		t.Fatalf("Connect against a Tron without declarations: %v", err)
	}
	connected.Wait()
	_ = r.Stop(context.Background())

	mu.Lock()
	defer mu.Unlock()
	for i, sent := range connections {
		if len(sent) != 2 || len(sent[0].Announcement.Jobs) != 1 || sent[1].Announcement.Jobs != nil {
			t.Fatalf("connection %d announced %+v, want once with jobs and once without", i+1, sent)
		}
		if strings.Join(sent[1].Announcement.HandlerKeys, ",") != "declares" {
			t.Fatalf("connection %d re-announced handler keys %v", i+1, sent[1].Announcement.HandlerKeys)
		}
	}
	if got := strings.Count(out.String(), DeclarationsNotSupported); got != 1 {
		t.Fatalf("logged %q %d times over two connections, want once:\n%s", DeclarationsNotSupported, got, out.String())
	}
	if !strings.Contains(out.String(), "level=WARN") {
		t.Fatalf("the missing support was not a warning: %s", out.String())
	}
}

// A Tron that reads the announcement but answers no jobs did not take them either.
func TestRunnerReportsATronThatAnswersNoJobsAsUnsupported(t *testing.T) {
	tron := newFakeTron(t, func(ctx context.Context, ws *websocket.Conn) error {
		if _, err := handshakeTron(ctx, ws, func(generated.AnnounceFrame) (interface{ Marshal() ([]byte, error) }, bool) {
			return &generated.AnnouncedFrame{Type: generated.TypeAnnounced}, true
		}); err != nil {
			return err
		}
		_, _, err := ws.Read(ctx)
		return err
	})
	out := &syncBuffer{}
	cfg := makeRunnerConfig(t, tron.URL)
	cfg.Logger = debugLogger(out)
	r, _ := New(cfg)
	_ = r.Handle("declares", func(context.Context, Delivery) Outcome { return Ok("") }, WithJob(JobDeclaration{Name: "nightly", Cron: "0 0 3 * * *"}))
	if err := r.Connect(context.Background()); err != nil {
		t.Fatalf("Connect: %v", err)
	}
	eventually(t, "the unsupported warning", func() bool { return strings.Contains(out.String(), DeclarationsNotSupported) })
	_ = r.Stop(context.Background())
}

// An announcement Tron refuses for another reason is still an announcement_rejected connect error,
// and a malformed_message answer to an announcement without jobs is not retried.
func TestRunnerDoesNotRetryAnAnnouncementWithoutJobs(t *testing.T) {
	tron := newFakeTron(t, func(ctx context.Context, ws *websocket.Conn) error {
		_, err := handshakeTron(ctx, ws, func(generated.AnnounceFrame) (interface{ Marshal() ([]byte, error) }, bool) {
			return &generated.ProtocolErrorFrame{Reason: generated.MalformedMessage, Type: generated.TypeProtocolError}, true
		})
		return err
	})
	r, _ := New(makeRunnerConfig(t, tron.URL))
	_ = r.Handle("plain", func(context.Context, Delivery) Outcome { return Ok("") })
	err := r.Connect(context.Background())
	var connectErr *ConnectError
	if !errors.As(err, &connectErr) || connectErr.Reason != generated.AnnouncementRejected || *connectErr.Violation != generated.MalformedMessage {
		t.Fatalf("Connect: got %v, want announcement_rejected (malformed_message)", err)
	}
}
