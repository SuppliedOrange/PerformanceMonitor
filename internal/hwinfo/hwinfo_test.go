package hwinfo

import (
	"reflect"
	"testing"
)

func TestFilterSidNames(t *testing.T) {

	names := []string{
		".DEFAULT",
		"S-1-5-21-1-2-1001_Classes",
		"S-1-5-21-1-2-1001",
		"S-1-5-18",
		"NotASid",
		"S-1-5-21-1-2-1000",
	}

	want := []string{"S-1-5-18", "S-1-5-21-1-2-1000", "S-1-5-21-1-2-1001"}

	got := filterSidNames(names)

	if !reflect.DeepEqual(got, want) {

		t.Errorf("filterSidNames = %v, want %v", got, want)
	}
}

func TestFilterSidNamesEmpty(t *testing.T) {

	if got := filterSidNames(nil); len(got) != 0 {

		t.Errorf("filterSidNames(nil) = %v, want empty", got)
	}
}
