/** Diagnostics sink. stdout belongs to the MCP protocol, so the default goes to stderr. */
export type Logger = (message: string) => void;

export const stderrLogger: Logger = (message) => {
  process.stderr.write(`[kensei-unity-mcp] ${message}\n`);
};

export const silentLogger: Logger = () => {};
