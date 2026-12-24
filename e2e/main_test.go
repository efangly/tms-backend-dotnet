//go:build e2e

// Package e2e is a black-box test suite that drives a running TMS Backend purely
// over HTTP, backed by a real MySQL/MariaDB schema dedicated to e2e (see
// .env.e2e.example; every test DELETEs its tables). It is excluded from a plain
// `go test ./...` by the "e2e" build tag.
//
// Run it with dotnet/e2e.ps1, which starts the server (same database,
// POLLING_AUTOSTART=false, no MQTT/Legacy API) and sets E2E_BASE_URL and
// E2E_ARCHIVE_DIR. TCP probe devices are simulated by fakeProbeServer.
package e2e

import (
	"bytes"
	"encoding/json"
	"io"
	"log"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/joho/godotenv"
)

var (
	baseURL    string
	archiveDir string
	httpClient = &http.Client{Timeout: 10 * time.Second}
	probe      *fakeProbeServer
)

func TestMain(m *testing.M) {
	if err := godotenv.Load(".env.e2e"); err != nil {
		log.Fatalf("e2e: failed to load .env.e2e (copy .env.e2e.example to .env.e2e and fill in real credentials): %v", err)
	}

	if err := connectDB(); err != nil {
		log.Fatalf("e2e: failed to connect to database: %v", err)
	}
	if err := db.AutoMigrate(
		&MasterMachine{},
		&TempLog{},
		&TempError{},
		&TempLogArchive{},
		&ArchiveManifest{},
	); err != nil {
		log.Fatalf("e2e: failed to migrate schema: %v", err)
	}

	baseURL = strings.TrimRight(os.Getenv("E2E_BASE_URL"), "/")
	if baseURL == "" {
		log.Fatal("e2e: E2E_BASE_URL is not set; run the suite with dotnet/e2e.ps1")
	}
	archiveDir = os.Getenv("E2E_ARCHIVE_DIR")
	if !filepath.IsAbs(archiveDir) {
		log.Fatalf("e2e: E2E_ARCHIVE_DIR must be the absolute ARCHIVE_DIR of the server at %s", baseURL)
	}
	tcpPort := os.Getenv("DEFAULT_TCP_PORT")
	if tcpPort == "" {
		tcpPort = "8899"
	}

	os.RemoveAll(archiveDir)
	if err := os.MkdirAll(archiveDir, 0755); err != nil {
		log.Fatalf("e2e: failed to create archive dir: %v", err)
	}

	if err := waitForHealth(10 * time.Second); err != nil {
		log.Fatalf("e2e: server never became healthy: %v", err)
	}

	// Listen on 0.0.0.0 (not just 127.0.0.1) so tests can use distinct
	// loopback addresses (127.0.0.1, 127.0.0.2, ...) as separate "machine IP"
	// identities that all reach the same fake device, keeping each test's
	// alert-state-machine key independent of run order.
	probe = newFakeProbeServer("0.0.0.0:" + tcpPort)
	if err := probe.Start(); err != nil {
		log.Fatalf("e2e: failed to start fake probe server: %v", err)
	}

	code := m.Run()

	probe.Stop()
	os.RemoveAll(archiveDir)
	os.Exit(code)
}

func waitForHealth(timeout time.Duration) error {
	deadline := time.Now().Add(timeout)
	var lastErr error
	for time.Now().Before(deadline) {
		resp, err := httpClient.Get(baseURL + "/health")
		if err == nil {
			resp.Body.Close()
			return nil
		}
		lastErr = err
		time.Sleep(100 * time.Millisecond)
	}
	return lastErr
}

// truncateAll clears every table the e2e suite touches so each test starts
// from a clean slate — including leftover master_machine rows, which would
// otherwise slow down (or corrupt) polling tests in later files.
func truncateAll(t *testing.T) {
	t.Helper()
	for _, tbl := range []string{"temp_error", "temp_log_archive", "temp_log", "archive_manifest", "master_machine"} {
		if err := db.Exec("DELETE FROM " + tbl).Error; err != nil {
			t.Fatalf("truncate %s: %v", tbl, err)
		}
	}
}

// doRequest performs a real HTTP round trip against the running e2e server
// and returns the response (body already drained/closed) plus its raw bytes.
func doRequest(t *testing.T, method, path string, body any) (*http.Response, []byte) {
	t.Helper()
	var reader io.Reader
	if body != nil {
		b, err := json.Marshal(body)
		if err != nil {
			t.Fatalf("marshal body: %v", err)
		}
		reader = bytes.NewReader(b)
	}
	req, err := http.NewRequest(method, baseURL+path, reader)
	if err != nil {
		t.Fatalf("new request %s %s: %v", method, path, err)
	}
	if body != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	resp, err := httpClient.Do(req)
	if err != nil {
		t.Fatalf("%s %s: %v", method, path, err)
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read body for %s %s: %v", method, path, err)
	}
	return resp, data
}

// createDevice is a small helper wrapping POST /api/devices for tests that
// just need a device to exist and don't care about the response.
func createDevice(t *testing.T, device map[string]any) {
	t.Helper()
	resp, body := doRequest(t, http.MethodPost, "/api/devices", device)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("createDevice: status = %d, body = %s", resp.StatusCode, body)
	}
}

// waitFor polls cond until it returns true or timeout elapses, failing the
// test otherwise. Used for the async paths (TriggerPoll runs in a goroutine).
func waitFor(t *testing.T, timeout time.Duration, cond func() bool) {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		if cond() {
			return
		}
		time.Sleep(100 * time.Millisecond)
	}
	t.Fatalf("condition not met within %v", timeout)
}
