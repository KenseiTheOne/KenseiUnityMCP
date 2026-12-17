import { createRequire } from 'node:module';
const pkg = createRequire(import.meta.url)('../package.json');
export const BRIDGE_NAME = pkg.name;
export const BRIDGE_VERSION = pkg.version;
export const CLIENT_ID = `${pkg.name}/${pkg.version}`;
