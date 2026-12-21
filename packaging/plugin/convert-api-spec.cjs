// Converts packaging\plugin\api.yml (the spec you edit) into the api.json that is packaged.
//
//   node convert-api-spec.cjs <api.yml> <api.json> <directory holding node_modules\js-yaml>
//
// VSPC 9.4 reads the plugin's REST specification to decide which requests to forward. It
// refused every request for this plugin with 403 after reading api.yml, while forwarding
// requests for Veeam Intelligence, whose spec is api.json. JSON is valid OpenAPI on every VSPC
// version (Veeam Intelligence shipped api.json on 9.2 and 9.3 as well), so the package carries
// JSON. The YAML stays the source so comments and one-line operations remain editable.
//
// The conversion also checks every operation object, because a malformed one is still valid
// YAML: an unquoted comma inside a flow mapping (`get: { summary: a (b, c), ... }`) ends the
// entry and leaves junk keys behind. That broke the HaloPSA plugin window on 9.2 (HTTP 500).
const fs = require('fs');
const path = require('path');

const [source, target, modulesRoot] = process.argv.slice(2);
if (!modulesRoot) {
  console.error('usage: node convert-api-spec.cjs <api.yml> <api.json> <dir containing node_modules/js-yaml>');
  process.exit(2);
}
const yaml = require(path.resolve(modulesRoot, 'node_modules', 'js-yaml'));
const load = yaml.safeLoad || yaml.load; // js-yaml 3 and 4

const METHODS = new Set(['get', 'put', 'post', 'delete', 'options', 'head', 'patch', 'trace']);
const PATH_ITEM_FIELDS = new Set(['summary', 'description', 'servers', 'parameters', '$ref']);
const OPERATION_FIELDS = new Set(['tags', 'summary', 'description', 'externalDocs', 'operationId',
  'parameters', 'requestBody', 'responses', 'callbacks', 'deprecated', 'security', 'servers']);

const spec = load(fs.readFileSync(source, 'utf8'));
const errors = [];
if (!spec || typeof spec !== 'object') errors.push('the document is empty');
else {
  if (!/^3\./.test(String(spec.openapi))) errors.push(`openapi must be 3.x, found ${spec.openapi}`);
  if (!spec.info || !spec.info.title || !spec.info.version) errors.push('info.title and info.version are required');
  if (!spec.paths || !Object.keys(spec.paths).length) errors.push('paths is empty');
}

const operationIds = new Map();
let operations = 0;
for (const [route, item] of Object.entries((spec && spec.paths) || {})) {
  if (!route.startsWith('/')) errors.push(`path "${route}" must start with /`);
  if (!item || typeof item !== 'object') { errors.push(`${route}: has no operations`); continue; }
  for (const [key, operation] of Object.entries(item)) {
    if (!METHODS.has(key)) {
      if (!PATH_ITEM_FIELDS.has(key) && !key.startsWith('x-')) errors.push(`${route}: unexpected key "${key}"`);
      continue;
    }
    operations++;
    const where = `${key.toUpperCase()} ${route}`;
    if (!operation || typeof operation !== 'object') { errors.push(`${where}: operation is empty`); continue; }
    // x-* are OpenAPI extensions, e.g. VSPC 9.4's x-allow-anonymous.
    for (const field of Object.keys(operation)) {
      if (!OPERATION_FIELDS.has(field) && !field.startsWith('x-')) errors.push(`${where}: unexpected field "${field}" (an unquoted comma in a one-line summary?)`);
    }
    for (const [field, value] of Object.entries(operation)) {
      if (value === null) errors.push(`${where}: field "${field}" has no value`);
    }
    if (!operation.responses || typeof operation.responses !== 'object' || !Object.keys(operation.responses).length) {
      errors.push(`${where}: responses is required`);
    }
    if (typeof operation.operationId !== 'string' || !operation.operationId) {
      errors.push(`${where}: operationId is required`);
    } else if (operationIds.has(operation.operationId)) {
      errors.push(`${where}: operationId "${operation.operationId}" is also used by ${operationIds.get(operation.operationId)}`);
    } else {
      operationIds.set(operation.operationId, where);
    }
  }
}

if (errors.length) {
  console.error(`REST specification ${source} is not valid:\n  ` + errors.join('\n  '));
  process.exit(1);
}

fs.writeFileSync(target, JSON.stringify(spec, null, 2) + '\n');
console.log(`REST specification: ${Object.keys(spec.paths).length} paths, ${operations} operations -> ${path.basename(target)}`);
