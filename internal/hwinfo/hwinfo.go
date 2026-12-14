// Package hwinfo reads the HWiNFO Gadget registry values.
//
// HWiNFO publishes every sensor marked "Report value in Gadget" as a numbered
// set of registry strings: Sensor0, Label0, Value0, ValueRaw0, Color0, then
// Sensor1 and so on. The numbering is not guaranteed to be consecutive: a
// configuration that enables sensors selectively can publish 0, 1, 2 and then
// 250 through 258. The original reader stopped at the first missing label and
// silently dropped everything above the gap, which upstream fixed in v1.2.1.
// This reader enumerates the value names instead, so gaps are kept.
//
// The caller caches the result and refreshes it every few seconds, which is
// still faster than the HWiNFO polling interval itself.
package hwinfo

import (
	"fmt"
	"sort"
	"strconv"
	"strings"

	"golang.org/x/sys/windows/registry"

	"performancemonitor-go/internal/frame"
)

const (
	// maxSensors caps how many sensors are returned, so a corrupt key cannot
	// produce an unbounded response.
	maxSensors = 512

	// maxSensorIndex bounds the numeric suffix a sensor id may carry. HWiNFO
	// uses small numbers and occasional high ones (250 and up); anything far
	// beyond that is not a sensor.
	maxSensorIndex = 65535
)

// Reader knows which registry location to prefer.
type Reader struct {

	userSID string
}

// New builds a reader. An empty SID means the standard locations only.
//
// @param userSID Optional security identifier for the HKEY_USERS fallback.
// @returns A reader bound to that SID.
func New(userSID string) Reader {

	return Reader{userSID: strings.TrimSpace(userSID)}
}

// Read returns the sensors from the best available location.
//
// Order matches the Python service: a configured SID first, then the machine
// wide key. Loaded user hives under HKEY_USERS are tried last, because the README
// documented it even though the Python code never tried it.
//
// @returns Sensors in id order, never nil.
func (r Reader) Read() []frame.Sensor {

	if r.userSID != "" {

		sensors := readPath(registry.USERS, r.userSID+`\SOFTWARE\HWiNFO64\VSB`)

		if len(sensors) > 0 {

			return sensors
		}
	}

	if sensors := readPath(registry.LOCAL_MACHINE, `SOFTWARE\HWiNFO64\VSB`); len(sensors) > 0 {

		return sensors
	}

	// Loaded user hives, for installs where HWiNFO publishes only under the
	// interactive user's hive. CURRENT_USER would be wrong here: the service
	// runs as LocalSystem, so its HKCU is the service profile, not the
	// logged-on user's hive. Enumerating HKEY_USERS reaches the real one.

	for _, sid := range loadedUserSIDs() {

		if sid == r.userSID {

			continue
		}

		if sensors := readPath(registry.USERS, sid+`\SOFTWARE\HWiNFO64\VSB`); len(sensors) > 0 {

			return sensors
		}
	}

	return []frame.Sensor{}
}

// loadedUserSIDs lists security identifiers with a loaded hive, sorted so
// the choice is deterministic when several users are logged on.
//
// @returns Sorted SID names, empty when enumeration is unavailable.
func loadedUserSIDs() []string {

	key, err := registry.OpenKey(registry.USERS, "", registry.ENUMERATE_SUB_KEYS|registry.QUERY_VALUE)

	if err != nil {

		return nil
	}

	defer key.Close()

	names, err := key.ReadSubKeyNames(-1)

	if err != nil {

		return nil
	}

	return filterSidNames(names)
}

// filterSidNames keeps hive names that are security identifiers. The
// _Classes side hives and .DEFAULT are excluded by the prefix rule.
//
// @param names Subkey names under HKEY_USERS.
// @returns Sorted SID names.
func filterSidNames(names []string) []string {

	result := []string{}

	for _, name := range names {

		if !strings.HasPrefix(name, "S-1-") || strings.HasSuffix(name, "_Classes") {

			continue
		}

		result = append(result, name)
	}

	sort.Strings(result)

	return result
}

// readPath reads one registry key into sensors.
//
// @param root Registry hive.
// @param path Key path inside that hive.
// @returns Sensors found in id order, empty when the key has no labels.
func readPath(root registry.Key, path string) []frame.Sensor {

	key, err := registry.OpenKey(root, path, registry.QUERY_VALUE)

	if err != nil {

		return nil
	}

	defer key.Close()

	// Read every value name once. A label is what makes a sensor real, so only
	// names of the form LabelN define the set of ids to report.

	names, err := key.ReadValueNames(-1)

	if err != nil {

		return nil
	}

	present := make(map[int]bool, len(names))

	for _, name := range names {

		if !strings.HasPrefix(name, "Label") {

			continue
		}

		index, convertErr := strconv.Atoi(strings.TrimPrefix(name, "Label"))

		if convertErr != nil || index < 0 || index > maxSensorIndex {

			continue
		}

		present[index] = true
	}

	if len(present) == 0 {

		return nil
	}

	// Sort for a stable response. Wallpapers label sensors by name, but tools
	// and people read the list, so id order is the least surprising.

	indexes := make([]int, 0, len(present))

	for index := range present {

		indexes = append(indexes, index)
	}

	sort.Ints(indexes)

	if len(indexes) > maxSensors {

		indexes = indexes[:maxSensors]
	}

	sensors := make([]frame.Sensor, 0, len(indexes))

	for _, index := range indexes {

		sensors = append(sensors, frame.Sensor{
			ID:       index,
			Sensor:   stringValue(key, fmt.Sprintf("Sensor%d", index)),
			Label:    stringValue(key, fmt.Sprintf("Label%d", index)),
			Value:    stringValue(key, fmt.Sprintf("Value%d", index)),
			ValueRaw: stringValue(key, fmt.Sprintf("ValueRaw%d", index)),
			Color:    stringValue(key, fmt.Sprintf("Color%d", index)),
		})
	}

	return sensors
}

// stringValue reads one optional string value.
//
// @param key Open registry key.
// @param name Value name.
// @returns The value, or nil when it is missing or not a string, which
// marshals to JSON null as in the original.
func stringValue(key registry.Key, name string) *string {

	value, _, err := key.GetStringValue(name)

	if err != nil {

		return nil
	}

	return &value
}
