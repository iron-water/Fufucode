# FuFuCode PlantUML Optional Diagram Plugin (`diagram.plantuml`)

Optional, self-contained PlantUML diagram renderer plugin for FuFuCode FUI.

## Capabilities

- **Pure-C# offline SVG renderer** (zero external runtime required):
  - Sequence diagrams (`participant`, `actor`, `database`, `->` / `-->` / `->>`, `autonumber`, `note over/left/right`, `alt` / `opt` / `loop` / `else` / `end`, `activate` / `deactivate`, `== divider ==`)
  - Class diagrams (`class`, `interface`, `abstract class`, `enum`, fields/methods compartments, `<|--`, `<|..`, `*--`, `o--`, `-->`, `..>`, packages)
  - Activity diagrams (`start`, `stop`, `:action;`, `if / then / elseif / else / endif`, `while / endwhile`, `repeat / repeat while`, `fork / fork again / end fork`, `partition`)
  - Use Case & Component diagrams (`actor`, `(UseCase)`, `[Component]`, `database`, `cloud`, `package`, arrows)
  - Dark & light terminal background adaptation
- **Optional local CLI delegation** (strictly local, zero network calls):
  - If a complex PlantUML dialect (such as `timing`, `nwdiag`, `salt`, `archimate`, `@startgantt`, `@startmindmap`) is encountered and a local `plantuml` executable (`PLANTUML_BIN` or on `PATH`) or `java` + `PLANTUML_JAR` is configured, delegates to local `plantuml -tsvg -pipe` with an 8-second timeout.
  - Set `FUFUCODE_PLANTUML_MODE=cli` to prefer local CLI when installed.

## Installation

Install into `<dataRoot>/plugins/diagram.plantuml/` (default `%LOCALAPPDATA%\FuFuCode\plugins\diagram.plantuml\`) with `manifest.json` and `FuFuCode.Extensions.DiagramPlantUml.dll`, or point `FUFUCODE_PLUGIN_DIRS` to the built plugin directory during development.
