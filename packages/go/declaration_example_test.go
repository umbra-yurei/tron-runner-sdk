package tronrunner_test

import (
	"context"
	"fmt"
	"log"
	"net/http"
	"net/http/httptest"
	"os"
	"regexp"
	"strings"
	"testing"
	"time"

	"github.com/coder/websocket"

	tronrunner "github.com/umbra-yurei/tron-runner-sdk/packages/go"
	"github.com/umbra-yurei/tron-runner-sdk/packages/go/generated"
)

// The declaration example in README.md, as written. The lines between the declaration-example markers are the
// README's block, and TestReadmeShowsTheDeclarationExampleExactlyAsTested keeps the two equal. keep receives the
// runner the example builds so the test can connect it.
func documentedDeclarationExample(store *tronrunner.FileSecretStore, keep func(*tronrunner.Runner)) error {
	// declaration-example:start
	runner, err := tronrunner.New(tronrunner.Config{
		BaseURL:     os.Getenv("TRON_URL"),
		Token:       os.Getenv("TRON_WORKER_KEY"),
		SecretStore: store,
		Hooks: tronrunner.Hooks{
			// A refusal or conflict is logged as a warning; every answer, with its typed reason, also arrives here.
			OnJobDeclared: func(result tronrunner.JobDeclared) {
				if result.Outcome.Status == generated.Refused {
					log.Printf("%s was refused: %s", result.Name, *result.Outcome.Reason)
				}
			},
		},
	})
	if err != nil {
		return err
	}

	nightly := tronrunner.JobDeclaration{
		Name:     "nightly-report",
		Cron:     "0 30 5 * * *", // cron with a seconds field
		TimeZone: "Europe/Stockholm",
		Overlap:  generated.OverlapPolicySkip,
		Retries: &tronrunner.Retries{
			MaxAttempts: 3, Backoff: generated.Exponential, InitialWait: 30 * time.Second, MaxWait: 10 * time.Minute, OnErr: true,
		},
		MissedRun:         tronrunner.DeferMissedRuns(1),
		Delivery:          tronrunner.DeliverToOneRunner(),
		DeliveryTimeout:   30 * time.Second,
		LatenessThreshold: 10 * time.Minute,
		Notifications:     &tronrunner.Notifications{Events: []generated.NotificationEvent{generated.Failed, generated.Missed}},
	}
	err = runner.Handle("send-report", func(ctx context.Context, d tronrunner.Delivery) tronrunner.Outcome {
		return tronrunner.Ok("sent the report for " + d.JobName)
	}, tronrunner.WithJob(nightly))
	if err != nil {
		return err
	}
	// A handler without a declaration, exactly as before.
	runner.Handle("ad-hoc", func(context.Context, tronrunner.Delivery) tronrunner.Outcome { return tronrunner.Ok("ran") })
	// declaration-example:end
	keep(runner)
	return nil
}

func TestReadmeDeclarationExampleAnnouncesItsJob(t *testing.T) {
	announced := make(chan generated.AnnounceFrame, 1)
	served := make(chan error, 1)
	tron := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != generated.RunnerChannelAddress {
			http.NotFound(w, r)
			return
		}
		ws, err := websocket.Accept(w, r, nil)
		if err != nil {
			return
		}
		defer ws.Close(websocket.StatusNormalClosure, "")
		ctx, cancel := context.WithTimeout(r.Context(), 10*time.Second)
		defer cancel()
		served <- announceOnce(ctx, ws, announced)
	}))
	defer tron.Close()

	t.Setenv("TRON_URL", tron.URL)
	t.Setenv("TRON_WORKER_KEY", "documented-key")
	store, err := tronrunner.NewFileSecretStore(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	var runner *tronrunner.Runner
	if err := documentedDeclarationExample(store, func(built *tronrunner.Runner) { runner = built }); err != nil {
		t.Fatalf("the documented declaration example: %v", err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	if err := runner.Connect(ctx); err != nil {
		t.Fatalf("connect: %v", err)
	}
	defer runner.Stop(context.Background())
	if err := <-served; err != nil {
		t.Fatal(err)
	}

	announce := <-announced
	if keys := announce.Announcement.HandlerKeys; strings.Join(keys, ",") != "ad-hoc,send-report" {
		t.Errorf("the runner announced handlers %v, want [ad-hoc send-report]", keys)
	}
	jobs := announce.Announcement.Jobs
	if len(jobs) != 1 || jobs[0].Name != "nightly-report" || jobs[0].HandlerKey != "send-report" ||
		jobs[0].TimeZone == nil || *jobs[0].TimeZone != "Europe/Stockholm" {
		t.Errorf("the runner declared %+v, want nightly-report on send-report in Europe/Stockholm", jobs)
	}
}

// announceOnce plays Tron up to the announcement: it authenticates the runner, hands its announce frame to
// announced and answers that the declared jobs were applied.
func announceOnce(ctx context.Context, ws *websocket.Conn, announced chan<- generated.AnnounceFrame) error {
	read := func(want generated.RunnerFrameKind) ([]byte, error) {
		_, data, err := ws.Read(ctx)
		if err != nil {
			return nil, err
		}
		tag, err := generated.UnmarshalRunnerFrameTag(data)
		if err != nil {
			return nil, err
		}
		if tag.Type != want {
			return nil, fmt.Errorf("expected a %s frame, got %s", want, tag.Type)
		}
		return data, nil
	}
	send := func(frame interface{ Marshal() ([]byte, error) }) error {
		data, err := frame.Marshal()
		if err != nil {
			return err
		}
		return ws.Write(ctx, websocket.MessageText, data)
	}

	if _, err := read(generated.RunnerFrameKindAuthenticate); err != nil {
		return err
	}
	if err := send(&generated.AuthenticatedFrame{SessionID: "session-1", Type: generated.TypeAuthenticated}); err != nil {
		return err
	}
	data, err := read(generated.RunnerFrameKindAnnounce)
	if err != nil {
		return err
	}
	announce, err := generated.UnmarshalAnnounceFrame(data)
	if err != nil {
		return err
	}
	announced <- announce
	results := make([]generated.JobDeclarationResult, 0, len(announce.Announcement.Jobs))
	for _, job := range announce.Announcement.Jobs {
		id := "job-" + job.Name
		results = append(results, generated.JobDeclarationResult{Name: job.Name, Outcome: generated.JobDeclarationOutcome{Status: generated.Applied, JobID: &id}})
	}
	return send(&generated.AnnouncedFrame{Jobs: results, Type: generated.TypeAnnounced})
}

func TestReadmeShowsTheDeclarationExampleExactlyAsTested(t *testing.T) {
	readme, err := os.ReadFile("README.md")
	if err != nil {
		t.Fatal(err)
	}
	documented := regexp.MustCompile("(?s)<!-- declaration-example:start -->\n```go\n(.*?)```\n<!-- declaration-example:end -->").FindSubmatch(readme)
	if documented == nil {
		t.Fatal("README.md has no declaration example block")
	}
	source, err := os.ReadFile("declaration_example_test.go")
	if err != nil {
		t.Fatal(err)
	}
	var tested strings.Builder
	inside := false
	for _, line := range strings.Split(string(source), "\n") {
		switch strings.TrimSpace(line) {
		case "// declaration-example:start":
			inside = true
		case "// declaration-example:end":
			inside = false
		default:
			if inside {
				tested.WriteString(strings.TrimPrefix(line, "\t") + "\n")
			}
		}
	}
	if got := tested.String(); got != string(documented[1]) {
		t.Errorf("README.md's declaration example differs from documentedDeclarationExample:\n--- README.md\n%s--- tested\n%s", documented[1], got)
	}
}
