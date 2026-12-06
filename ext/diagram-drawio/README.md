# Fufucode Draw.io Optional Diagram Plugin (`diagram.drawio`)

Optional, self-contained Draw.io / mxGraph diagram renderer plugin for Fufucode FUI.

## Capabilities

- **Fenced blocks & files**:
  - Fenced ```` ```drawio ````, ```` ```mxgraph ````, ```` ```diagrams.net ```` blocks
  - `.drawio` and `.drawio.xml` files
  - `.drawio.svg` and `.drawio.png` pass-through (with automatic safe re-rendering of embedded `mxfile` XML when an exported `.drawio.svg` uses `<foreignObject>`)
- **Payload decoding**:
  - Raw `<mxGraphModel>` XML
  - Standard compressed `<mxfile><diagram>base64(deflateRaw(encodeURIComponent(xml)))</diagram></mxfile>` payloads
  - `<UserObject>` / `<object>` cell wrappers and relative nested parent coordinates
- **Pure-C# vector SVG renderer**:
  - Vertex shapes: rectangle, rounded rectangle, ellipse, rhombus/diamond, cylinder/database, hexagon, parallelogram, trapezoid, triangle, cloud, document, note, UML actor, swimlane, process, text
  - Styles: `fillColor`, `strokeColor`, `strokeWidth`, `fontColor`, `fontSize`, `fontStyle`, `rounded`, `dashed`, `opacity`, `rotation`, alignment
  - Edges: waypoints, straight / orthogonal / curved routing, `exitX`/`exitY`/`entryX`/`entryY` ports, `startArrow`/`endArrow` (`classic`, `block`, `open`, `diamond`, `oval`), inline and child `edgeLabel` badges
  - Automatic dark/light terminal background and text contrast adaptation

## Installation

Install into `<dataRoot>/plugins/diagram.drawio/` (default `%LOCALAPPDATA%\Fufucode\plugins\diagram.drawio\`) with `manifest.json` and `Fufucode.Extensions.DiagramDrawio.dll`, or point `FUFUCODE_PLUGIN_DIRS` to the built plugin directory during development.
