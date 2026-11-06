import { render } from "preact";
import { applyTheme, loadTheme } from "../ui/theme";
import { StatsPage } from "./StatsPage";
import "./stats.css";

applyTheme(loadTheme());

render(<StatsPage />, document.getElementById("app")!);
