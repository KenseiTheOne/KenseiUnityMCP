export const stderrLogger = (message) => {
    process.stderr.write(`[kensei-unity-mcp] ${message}\n`);
};
export const silentLogger = () => { };
