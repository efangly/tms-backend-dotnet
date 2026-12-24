//go:build e2e

package e2e

import (
	"bytes"
	"encoding/json"
	"net/http"
	"testing"
	"time"
)

// A Report Job over an empty date range: create, poll, download the PDF.
func TestReportJobProducesAPDF(t *testing.T) {
	truncateAll(t)
	today := time.Now().Format("2006-01-02")
	resp, body := doRequest(t, http.MethodPost, "/api/reports/templog/jobs",
		map[string]any{"startDate": today, "endDate": today})
	if resp.StatusCode != http.StatusAccepted {
		t.Fatalf("create: status %d: %s", resp.StatusCode, body)
	}
	var job struct {
		JobID  string `json:"jobId"`
		Status string `json:"status"`
		Error  string `json:"error"`
	}
	if err := json.Unmarshal(body, &job); err != nil || job.JobID == "" {
		t.Fatalf("create: bad body %s: %v", body, err)
	}

	waitFor(t, 30*time.Second, func() bool {
		_, b := doRequest(t, http.MethodGet, "/api/reports/jobs/"+job.JobID, nil)
		if err := json.Unmarshal(b, &job); err != nil {
			t.Fatalf("status: %v", err)
		}
		if job.Status == "failed" {
			t.Fatalf("job failed: %s", job.Error)
		}
		return job.Status == "done"
	})

	resp, pdf := doRequest(t, http.MethodGet, "/api/reports/jobs/"+job.JobID+"/file", nil)
	if resp.StatusCode != http.StatusOK || !bytes.HasPrefix(pdf, []byte("%PDF-")) {
		t.Fatalf("file: status %d, %d bytes", resp.StatusCode, len(pdf))
	}
}
