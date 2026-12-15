# NyaFsPx4

PX4 autopilot firmware package reader (`image.px4`, aliases `px4`, `px4fw`).

A `.px4` file is a **JSON manifest**, not a binary container:

```json
{
  "board_id": 41777,
  "magic": "PX4FWv2",
  "description": "Firmware for the voxl2-io board",
  "build_time": 1795483126,
  "summary": "voxl2io",
  "version": "2.0",
  "image_size": 40688,
  "image_maxsize": 61440,
  "git_identity": "v1.18.0",
  "board_revision": 0,
  "git_hash": "935addf1…",
  "parameter_xml_size": 55210,
  "parameter_xml": "<base64 of zlib-compressed XML>",
  "mav_autopilot": 12,
  "airframe_xml_size": 154,
  "airframe_xml": "<base64 of zlib-compressed XML>",
  "image": "<base64 of zlib-compressed firmware>"
}
```

The plugin inflates the fields and exposes:

- `image` — the decoded firmware (ARM Cortex-M vector table first);
- `parameters.xml` — the parameter set;
- `airframe.xml` — the airframe description.

Options report board id/revision, version/summary, git identity, build time and
the declared image sizes. Read-only; the manifest itself is never rebuilt.

Validated on `modalai_voxl2-io_default.px4` from PX4-Autopilot v1.18.0
(40,688-byte image, 55,210-byte parameter XML).

## Samples

- `.px4` assets in PX4 releases: https://github.com/PX4/PX4-Autopilot/releases (e.g. v1.18.0 `modalai_voxl2-io_default.px4`). Tests: `Px4Tests`.
