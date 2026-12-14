const assert = require('node:assert/strict');
const path = require('node:path');
const { test } = require('node:test');

const base = {
    name: 'saved', assemblies: ['/saved/App.dll'], imports: ['App'], packages: ['Humanizer'], prelude: 'var x = 1;',
    missing: [], context: 'App.SavedContext', provider: 'sqlserver', connectionString: 'Server=saved',
    appSettings: ['/saved/appsettings.json'], services: ['App.Di.AddApp'],
};

test('header without profile directives is left alone', () => {
    const { parseScriptHeader } = require('../out/inlineProfile');
    const text = '@namespace System.Text\n@kind Statements\nvar a = 1;\n@assembly not-a-directive.dll';
    const header = parseScriptHeader(text);
    assert.equal(header.inline, undefined);
    assert.equal(header.profileName, undefined);
    assert.equal(header.body, text);
});

test('profile directives are read and blanked without moving offsets', () => {
    const { parseScriptHeader } = require('../out/inlineProfile');
    const text = [
        '// @assembly ./bin/App.dll', '@package Humanizer@2.14.1', '@namespace App', '',
        '@context App.Data.AppDbContext', '@provider SQLite', '@connectionString Data Source=my app.db',
        '@appsettings appsettings.json', '@service App.Di.AddApp', '@framework net11.0', '@efcore 9.0.1',
        'Db.Customers.Count()',
    ].join('\r\n');
    const header = parseScriptHeader(text);
    assert.deepEqual(header.errors, []);
    assert.deepEqual(header.inline, {
        assemblies: ['./bin/App.dll'], packages: ['Humanizer@2.14.1'], appSettings: ['appsettings.json'],
        services: ['App.Di.AddApp'], context: 'App.Data.AppDbContext', provider: 'sqlite',
        connectionString: 'Data Source=my app.db', targetFramework: 'net11.0', efCoreVersion: '9.0.1',
    });
    assert.equal(header.body.length, text.length);
    assert.equal(header.body.indexOf('Db.Customers'), text.indexOf('Db.Customers'));
    assert.match(header.body, /@namespace App/);
    assert.doesNotMatch(header.body, /@assembly|@connectionString|@efcore/);
});

test('comments may sit above and between directives', () => {
    const { parseScriptHeader } = require('../out/inlineProfile');
    const header = parseScriptHeader('// What this script is for\n@profile saved\n// extra package\n@package Dapper\nvar a = 1;\n// @package Late');
    assert.equal(header.profileName, 'saved');
    assert.deepEqual(header.inline.packages, ['Dapper']);
});

test('invalid directive values are reported', () => {
    const { parseScriptHeader } = require('../out/inlineProfile');
    const header = parseScriptHeader('@framework net6.0\n@factory Create\n@factory App.Factory.Build\n1');
    assert.equal(header.errors.length, 2);
    assert.equal(header.inline.contextFactoryType, 'App.Factory');
    assert.equal(header.inline.contextFactoryMethod, 'Build');
});

test('a script-only profile ignores saved settings and resolves paths beside the script', () => {
    const { applyInlineProfile, parseScriptHeader, INLINE_PROFILE_NAME } = require('../out/inlineProfile');
    const { inline } = parseScriptHeader('@assembly bin/App.dll\n@assembly bin/Gone.dll\n@appsettings appsettings.json\n1');
    const dir = path.resolve('/scripts');
    const profile = applyInlineProfile(undefined, inline, dir, file => !file.endsWith('Gone.dll'));
    assert.equal(profile.name, INLINE_PROFILE_NAME);
    assert.deepEqual(profile.assemblies, [path.join(dir, 'bin', 'App.dll')]);
    assert.deepEqual(profile.missing, [path.join(dir, 'bin', 'Gone.dll')]);
    assert.deepEqual(profile.appSettings, [path.join(dir, 'appsettings.json')]);
    assert.equal(profile.context, undefined);
    assert.equal(profile.prelude, undefined);
});

test('directives layer over a named profile: lists append, values replace', () => {
    const { applyInlineProfile, parseScriptHeader } = require('../out/inlineProfile');
    const header = parseScriptHeader('@profile saved\n@package Dapper\n@connection Server=script\n@service App.Di.AddExtras\n1');
    assert.equal(header.profileName, 'saved');
    const profile = applyInlineProfile(base, header.inline, undefined, () => true);
    assert.equal(profile.name, 'saved');
    assert.deepEqual(profile.packages, ['Humanizer', 'Dapper']);
    assert.deepEqual(profile.services, ['App.Di.AddApp', 'App.Di.AddExtras']);
    assert.equal(profile.connectionString, 'Server=script');
    assert.equal(profile.context, 'App.SavedContext');
    assert.equal(profile.provider, 'sqlserver');
    assert.equal(profile.prelude, 'var x = 1;');
});

test('a script factory replaces the base context', () => {
    const { applyInlineProfile, parseScriptHeader } = require('../out/inlineProfile');
    const { inline } = parseScriptHeader('@factory App.Factory.Build\n1');
    const profile = applyInlineProfile(base, inline, undefined, () => true);
    assert.equal(profile.context, undefined);
    assert.equal(profile.contextFactoryType, 'App.Factory');
});

test('@host, @environment and @project are read like the command-line tool reads them', () => {
    const { parseScriptHeader, applyInlineProfile } = require('../out/inlineProfile');
    const text = '@project "../My App" -c Release\n@host\n@environment Staging\n@namespace App\n1';
    const header = parseScriptHeader(text);
    assert.deepEqual(header.errors, []);
    assert.equal(header.body.length, text.length);
    assert.ok(!/@project|@host|@environment/.test(header.body));
    assert.ok(header.body.includes('@namespace App'));
    assert.deepEqual(header.inline.projects, [{ path: '../My App', args: ['-c', 'Release'] }]);
    assert.equal(header.inline.host, true);
    assert.equal(header.inline.environment, 'Staging');

    const profile = applyInlineProfile(undefined, header.inline, path.resolve('/repo/scripts'), () => true);
    assert.deepEqual(profile.projects, [{ path: path.resolve('/repo/My App'), args: ['-c', 'Release'] }]);
    assert.equal(profile.host, true);
    assert.equal(profile.environment, 'Staging');
});

test('a profile file is found in the script folder or above it and supplies its namespaces', () => {
    const { findProfileFile, headerNamespaces } = require('../out/inlineProfile');
    const wanted = path.join(path.resolve('/repo'), '.linqrunner', 'default.linq');
    const found = findProfileFile('default', path.resolve('/repo/scripts/deep'), file => file === wanted);
    assert.deepEqual(found, { file: wanted, baseDir: path.resolve('/repo') });
    assert.equal(findProfileFile('other', path.resolve('/repo/scripts'), file => file === wanted), undefined);
    assert.deepEqual(headerNamespaces('@project App\r\n// @namespace App.Data\r\n@namespace App\r\n'), ['App.Data', 'App']);
});

test('code below a profile file\'s directives is its setup; directives and comments alone are not', () => {
    const { parseScriptHeader, profileSetup } = require('../out/inlineProfile');
    const onlySettings = parseScriptHeader('@project App\n@namespace App\n// nothing else\n');
    assert.equal(profileSetup(onlySettings.body), undefined);
    const withCode = parseScriptHeader('@project App\n@namespace App\n\nvar tenant = "acme";\n');
    assert.match(profileSetup(withCode.body), /var tenant = "acme";$/);
    assert.ok(!profileSetup(withCode.body).includes('@project'));
});

test('project build arguments become MSBuild properties and a loadable framework is chosen', () => {
    const { msbuildProperties, pickFramework } = require('../out/projectResolver');
    assert.deepEqual(
        msbuildProperties(['-c', 'Release', '--framework=net9.0', '-p:Foo=1', '--no-restore']),
        ['-p:Configuration=Release', '-p:TargetFramework=net9.0', '-p:Foo=1']);
    assert.throws(() => msbuildProperties(['-c']), /needs a value/);
    assert.equal(pickFramework(['netstandard2.0', 'net8.0', 'net11.0', 'net9.0-windows'], 10), 'net9.0-windows');
    assert.equal(pickFramework(['net48'], 10), undefined);
});
