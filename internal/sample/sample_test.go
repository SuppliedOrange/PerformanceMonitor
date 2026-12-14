//go:build windows

package sample

import (
	"math"
	"testing"
)

func TestCounterDelta(t *testing.T) {

	cases := []struct {
		current  uint64
		previous uint64
		want     uint64
	}{
		{10, 3, 7},
		{3, 10, 0},
		{0, 0, 0},
		{5, 5, 0},
	}

	for _, testCase := range cases {

		if got := counterDelta(testCase.current, testCase.previous); got != testCase.want {

			t.Errorf("counterDelta(%d, %d) = %d, want %d", testCase.current, testCase.previous, got, testCase.want)
		}
	}
}

func TestRound1(t *testing.T) {

	cases := []struct {
		value float64
		want  float64
	}{
		{1.24, 1.2},
		{1.25, 1.3},
		{0, 0},
		{math.NaN(), 0},
		{math.Inf(1), 0},
		{math.Inf(-1), 0},
	}

	for _, testCase := range cases {

		if got := round1(testCase.value); got != testCase.want {

			t.Errorf("round1(%v) = %v, want %v", testCase.value, got, testCase.want)
		}
	}
}

func TestPickPrimaryAdapterLargestDedicated(t *testing.T) {

	totals := map[string]uint64{
		"00000000_00000002": 100,
		"00000000_00000001": 100,
		"00000000_00000003": 50,
	}

	names := map[string]string{
		"00000000_00000001": "GPU B",
		"00000000_00000002": "GPU A",
		"00000000_00000003": "GPU C",
	}

	if got := pickPrimaryAdapter(totals, names); got != "00000000_00000001" {

		t.Errorf("primary = %q, want deterministic smallest key among the largest", got)
	}
}

func TestPickPrimaryAdapterEnvOverride(t *testing.T) {

	t.Setenv("PERFMON_GPU_ADAPTER", "radeon")

	totals := map[string]uint64{
		"00000000_00000001": 1 << 34,
		"00000000_00000009": 1 << 28,
	}

	names := map[string]string{
		"00000000_00000001": "NVIDIA GeForce RTX 5070 Ti",
		"00000000_00000009": "AMD Radeon(TM) Graphics",
	}

	if got := pickPrimaryAdapter(totals, names); got != "00000000_00000009" {

		t.Errorf("primary = %q, want the Radeon adapter", got)
	}
}

func TestPickPrimaryAdapterZeroDedicatedStillPicks(t *testing.T) {

	totals := map[string]uint64{
		"00000000_00000007": 0,
	}

	names := map[string]string{
		"00000000_00000007": "Integrated GPU",
	}

	if got := pickPrimaryAdapter(totals, names); got != "00000000_00000007" {

		t.Errorf("primary = %q, want the only adapter", got)
	}
}
