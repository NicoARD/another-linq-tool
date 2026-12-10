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

test('@host reports that it needs the command-line tool', () => {
    const { parseScriptHeader } = require('../out/inlineProfile');
    const header = parseScriptHeader('@assembly App.dll\n@host\n@environment Staging\n1');
    assert.equal(header.errors.length, 2);
    assert.match(header.errors[0], /@host and @environment are only supported/);
    assert.deepEqual(header.inline.assemblies, ['App.dll']);
    assert.ok(!header.body.includes('@host'));
});

test('@project reports that it needs the command-line tool', () => {
    const { parseScriptHeader } = require('../out/inlineProfile');
    const text = '@project ../App -c Release\n@namespace App\n1';
    const header = parseScriptHeader(text);
    assert.match(header.errors[0], /@project is only supported by the linqrunner command-line tool/);
    assert.equal(header.body.length, text.length);
    assert.ok(!header.body.includes('@project'));
});
