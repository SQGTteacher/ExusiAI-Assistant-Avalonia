# Third-party notices — ClassIsland

This ExusiAI plugin is a source-derived ClassIsland compatibility implementation.

- Project: ClassIsland
- Upstream repository: https://github.com/ClassIsland/ClassIsland
- Misha development branch: `develop/v2/misha-alpha`
- Misha baseline reviewed for this implementation: `08808615899d1a4abb8e0ef576bf1e247adde10f`
- Original project authors and contributors: the ClassIsland project contributors, including HelloWRC
- ExusiAI integration/port maintainer: SQGTteacher
- License: GNU General Public License version 3 (GPL-3.0)

The complete corresponding ClassIsland source is available from the upstream repository at the commit above. ExusiAI does not claim authorship of ClassIsland itself and retains the upstream data-contract names required for Profile and timetable compatibility.

Version 2.0.0 no longer redistributes or launches a separate ClassIsland runtime. The island is hosted by ExusiAI itself; this plugin only reads and writes `Settings.IsMainWindowVisible` through the shared ClassIsland assembly and shows or hides the host's main window.

The optional SQGT Liquid Glass optical palette is adapted from the user-supplied `SQGT-LiquidGlass-Avalonia-1.2.0-optical-preview` theme by SQGTteacher, licensed under the MIT License.
