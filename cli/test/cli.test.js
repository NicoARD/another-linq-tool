// Smoke tests for the linqrunner command-line tool. Build it first:
//   dotnet build cli/LinqRunner.Cli
//   node --test cli/test
const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test, after } = require('node:test');

const root = path.resolve(__dirname, '..', '..');
const cli = path.join(root, 'cli', 'LinqRunner.Cli', 'bin', 'Debug', 'net8.0', 'LinqRunner.Cli.dll');

// The background processes these runs leave behind are kept apart from the user's own and ended afterwards.
const env = { ...process.env, LINQRUNNER_SERVER_HOME: fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-servers-')), LINQRUNNER_SERVER_IDLE: '120' };
after(() => spawnSync('dotnet', [cli, 'server', 'stop'], { env }));

function run(args, input, extraEnv) {
    const result = spawnSync('dotnet', [cli, ...args], { input, encoding: 'utf8', cwd: os.tmpdir(), env: { ...env, ...extraEnv } });
    return { code: result.status, out: result.stdout.replace(/\r\n/g, '\n'), err: result.stderr.replace(/\r\n/g, '\n') };
}

test('help lists the options and exits 0', () => {
    const { code, out } = run(['--help']);
    assert.equal(code, 0);
    assert.match(out, /Usage:\n\s+linqrunner <script> \[options\]/);
    assert.match(out, /--appsettings <path>/);
});

test('a sequence result is printed as a table', () => {
    const { code, out, err } = run([path.join(root, 'examples', 'hello.linq')]);
    assert.equal(code, 0, err);
    assert.equal(out, 'Name   Age\n-----  ---\nAda    36\nGrace  45\n(2 rows)\n');
});

test('options may come before the script and limit the rows', () => {
    const { code, out } = run(['--limit=1', path.join(root, 'examples', 'hello.linq')]);
    assert.equal(code, 0);
    assert.match(out, /Ada\s+36\n\(first 1 rows shown/);
    assert.doesNotMatch(out, /Grace/);
});

test('script from stdin: console output, then the value', () => {
    const { code, out } = run(['-'], 'Console.WriteLine("hi");\nnew { A = 1, Name = "x" }');
    assert.equal(code, 0);
    assert.equal(out, 'hi\nA    : 1\nName : x\n');
});

test('--json prints the raw result', () => {
    const { code, out } = run(['-', '--json'], '1 + 1');
    assert.equal(code, 0);
    const result = JSON.parse(out);
    assert.equal(result.status, 'success');
    assert.equal(result.value.text, '2');
});

test('a compile error goes to stderr with its position and exits 1', () => {
    const { code, out, err } = run(['-'], '\nint x = "a";');
    assert.equal(code, 1);
    assert.equal(out, '');
    assert.match(err, /^<stdin>\(2,9\): error CS0029:/);
});

test('a runtime error reports the exception chain and exits 1', () => {
    const { code, err } = run(['-'], 'throw new InvalidOperationException("boom", new Exception("inner"));');
    assert.equal(code, 1);
    assert.match(err, /error: System\.InvalidOperationException: boom\n\s+caused by: System\.Exception: inner/);
});

test('usage mistakes exit 2 with a hint', () => {
    for (const args of [['x.linq', '--nope'], ['x.linq', '--limit'], ['--limit', 'abc', 'x.linq'], ['a.linq', 'b.linq'], ['--json']]) {
        const { code, err } = run(args);
        assert.equal(code, 2, args.join(' '));
        assert.match(err, /^error: /);
    }
    assert.match(run(['missing.linq']).err, /Script file not found: missing\.linq/);
});

test('--bypass-query-filters applies to the context the application registers', (t) => {
    const fixtureDir = path.join(root, 'fixtures', 'TestModel');
    const fixture = path.join(fixtureDir, 'bin', 'Debug', 'net9.0', 'TestModel.dll');
    if (!fs.existsSync(fixture)) {
        t.skip('fixture not built: dotnet build fixtures/TestModel');
        return;
    }
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    const script = path.join(dir, 'notes.linq');
    fs.writeFileSync(script, [
        `@assembly ${fixture}`,
        `@appsettings ${path.join(fixtureDir, 'appsettings.json')}`,
        '@service TestModel.ServiceRegistration.AddTestModel',
        '@context TestModel.TestDbContext',
        'Db.Database.EnsureCreated();',
        'Db.Notes.Count()',
    ].join('\n'));

    const filtered = spawnSync('dotnet', [cli, script], { encoding: 'utf8', cwd: dir, env });
    assert.equal(filtered.status, 0, filtered.stderr);
    assert.equal(filtered.stdout.trim(), '1');

    const bypassed = spawnSync('dotnet', [cli, script, '--bypass-query-filters'], { encoding: 'utf8', cwd: dir, env });
    assert.equal(bypassed.status, 0, bypassed.stderr);
    assert.equal(bypassed.stdout.trim(), '2');

    // One background process serves all three runs, and a query compiled one way must not be reused the other way.
    const again = spawnSync('dotnet', [cli, script], { encoding: 'utf8', cwd: dir, env });
    assert.equal(again.stdout.trim(), '1');
});

test('@project builds a project and references its output, with build arguments', () => {
    const project = path.join(root, 'fixtures', 'TestModel');
    const script = `@project ${project}\n@namespace TestModel\nSampleData.Customers.Count`;
    const byFolder = run(['-'], script);
    assert.equal(byFolder.code, 0, byFolder.err);
    assert.equal(byFolder.out, '3\n');

    const release = run(['-', '--project', `"${path.join(project, 'TestModel.csproj')}" -c Release`],
        'System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(typeof(TestModel.Customer).Assembly.Location)))');
    assert.equal(release.code, 0, release.err);

    const missing = run(['-', '--no-build', '--project', path.join(root, 'fixtures', 'Nope')], '1');
    assert.equal(missing.code, 2);
    assert.match(missing.err, /Project not found/);
});

test('@host takes the services from the application startup without running past Build()', () => {
    const app = path.join(root, 'fixtures', 'TestApp');
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    const script = [
        `@project ${app}`,
        '@host',
        '@namespace TestApp',
        '@context TestModel.TestDbContext',
        'var handler = Services.GetRequiredService<GreetCustomerHandler>();',
        'handler.Handle(new GreetCustomer(1)) + " | " + StartupMarker.RanPastBuild + " | " + System.IO.Path.GetFileName(Db.Database.GetDbConnection().DataSource)',
    ].join('\n');
    const environment = { ...env };
    delete environment.ASPNETCORE_ENVIRONMENT;
    delete environment.DOTNET_ENVIRONMENT;
    const runIn = (args) => {
        const result = spawnSync('dotnet', [cli, '-', ...args], { input: script, encoding: 'utf8', cwd: dir, env: environment });
        return { code: result.status, out: result.stdout.replace(/\r\n/g, '\n'), err: result.stderr };
    };

    // Development by default, as with dotnet run; settings come from the project folder.
    const development = runIn([]);
    assert.equal(development.code, 0, development.err);
    assert.equal(development.out, 'hello from Development, Ada (Development) | False | testapp.sqlite\n');
    // The application logs through Serilog to the console, at startup and in the handler. None of it
    // reaches the result or standard error unless --logs asks for it.
    assert.doesNotMatch(development.err, /TestApp is starting|INF|WRN/);
    const logged = runIn(['--logs']);
    assert.match(logged.out, /Greeting customer 1[\s\S]*Executed DbCommand/);
    assert.match(logged.err, /TestApp is starting/);
    // The application ran from its own folder, so its relative database path landed there, not here.
    assert.equal(fs.existsSync(path.join(dir, 'testapp.sqlite')), false);

    const production = runIn(['--environment', 'Production']);
    assert.equal(production.out, 'hello from the app, Ada (Production) | False | testapp.sqlite\n');

    // The script's own database settings still replace the application's registration.
    const overridden = runIn(['--provider', 'sqlite', '--connection', `Data Source=${path.join(dir, 'mine.sqlite')}`]);
    assert.equal(overridden.out, 'hello from Development, Ada (Development) | False | mine.sqlite\n');
});

test('@project builds to a folder of its own while the application is running', { skip: process.platform !== 'win32' }, async () => {
    const app = path.join(root, 'fixtures', 'TestApp');
    const first = run(['-', '--project', app], '1');
    assert.equal(first.code, 0, first.err);
    assert.doesNotMatch(first.err, /is running/);

    // A running application holds its assemblies the way this does: open, and not shared for writing.
    const assembly = path.join(app, 'bin', 'Debug', 'net9.0', 'TestApp.dll');
    const holder = require('node:child_process').spawn('powershell', ['-NoProfile', '-Command',
        `$f = [IO.File]::Open('${assembly}', 'Open', 'Read', 'Read'); 'held'; Start-Sleep 120`]);
    try {
        await new Promise((resolve, reject) => { holder.stdout.once('data', resolve); holder.once('exit', reject); });
        // The note is printed the first time the folder is used, and after that only with -v.
        fs.rmSync(path.join(app, 'obj', 'linqrunner'), { recursive: true, force: true });
        const script = 'Services.GetRequiredService<TestApp.GreetCustomerHandler>().Handle(new TestApp.GreetCustomer(1))';
        const result = run(['-', '--project', app, '--host'], script);
        assert.equal(result.code, 0, result.err);
        assert.match(result.err, /note: TestApp is running and holds its build output, so it was built to .*obj\/linqrunner\//);
        assert.equal(run(['-', '--project', app, '--host'], script).err, '');
        assert.match(run(['-', '--project', app, '--host', '-v'], script).err, /note: TestApp is running/);
        assert.match(result.out, /hello from Development, Ada/);
        assert.ok(fs.existsSync(path.join(app, 'obj', 'linqrunner', 'TestApp.dll')));
    } finally {
        holder.kill();
    }
});

test('@host explains itself when no referenced assembly is an application', () => {
    const result = run(['-', '--host', '--project', path.join(root, 'fixtures', 'TestModel')], '1');
    assert.equal(result.code, 2);
    assert.match(result.err, /none of the referenced assemblies has an entry point/);
});

test('--describe lists globals, sets, services and types; --describe-type lists members', () => {
    const app = path.join(root, 'fixtures', 'TestApp');
    const overview = run(['--describe', '--project', app, '--host', '--context', 'TestModel.TestDbContext']);
    assert.equal(overview.code, 0, overview.err);
    assert.match(overview.out, /Db\s+TestModel\.TestDbContext/);
    assert.match(overview.out, /Db\.Customers\s+\(Customer\)\s+Id: int, Name: string, IsActive: bool/);
    assert.match(overview.out, /Scoped\s+GreetCustomerHandler/);
    assert.match(overview.out, /TestApp: DefaultComparer<T>, GreetCustomer, GreetCustomerHandler, StartupMarker/);

    const members = run(['--project', app, '--describe-type', 'GreetCustomerHandler']);
    assert.equal(members.code, 0, members.err);
    assert.match(members.out, /class TestApp\.GreetCustomerHandler/);
    assert.match(members.out, /string Handle\(GreetCustomer request\)/);

    const none = run(['--project', app, '--describe-type', 'NoSuchThing']);
    assert.match(none.out, /No public type matches 'NoSuchThing'/);
});

test('--check compiles against the loaded settings without running the script', () => {
    const marker = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-')), 'ran.txt');
    const script = `System.IO.File.WriteAllText(@"${marker}", "ran");`;
    const ok = run(['-', '--check'], script);
    assert.equal(ok.code, 0, ok.err);
    assert.match(ok.out, /^ok: /);
    assert.equal(fs.existsSync(marker), false);

    const broken = run(['-', '--check'], 'Nope.Thing()');
    assert.equal(broken.code, 1);
    assert.match(broken.err, /error CS0103/);
});

test('--describe-type lists a namespace, and --describe stays short for a large assembly', () => {
    const listed = run(['--describe-type', 'TestApp', '--project', path.join(root, 'fixtures', 'TestApp')]);
    assert.equal(listed.code, 0, listed.err);
    assert.match(listed.out, /namespace TestApp\s+\(4 types\)\n\s+DefaultComparer<T>, GreetCustomer, GreetCustomerHandler, StartupMarker/);

    // Hundreds of public types: namespaces with counts, not every name.
    const large = run(['--describe', '--assembly', path.join(path.dirname(cli), 'Microsoft.CodeAnalysis.dll')]);
    assert.equal(large.code, 0, large.err);
    assert.match(large.out, /Microsoft\.CodeAnalysis\s+\(\d+\)/);
    assert.match(large.out, /only the namespaces are listed/);
    assert.ok(large.out.length < 2000, `overview was ${large.out.length} characters`);
});

test('--describe folds a family of library registrations into one line and --describe-type lists it', () => {
    const app = path.join(root, 'fixtures', 'TestApp');
    const overview = run(['--describe', '--project', app, '--host']);
    assert.equal(overview.code, 0, overview.err);
    assert.match(overview.out, /7 x\s+IComparer<T>\s+\(list them: --describe-type IComparer\)/);
    assert.doesNotMatch(overview.out, /DefaultComparer<int>/);
    assert.match(overview.out, /Scoped\s+GreetCustomerHandler/);

    const family = run(['--describe-type', 'IComparer', '--project', app, '--host']);
    assert.match(family.out, /registered as a service \(7\):[\s\S]*IComparer<int>\s+->\s+DefaultComparer<int>/);
});

test('a compile error for a guessed name says where the type is or what the type has', () => {
    const app = path.join(root, 'fixtures', 'TestApp');
    const result = run(['-', '--project', app, '--host', '--context', 'TestModel.TestDbContext'],
        'var handler = Services.GetRequiredService<GreetCustomerHandler>();\nDb.Customers.First().FullName');
    assert.equal(result.code, 1);
    assert.match(result.err, /error CS0246: .*GreetCustomerHandler is in TestApp: add '@namespace TestApp' at the top\./);
    assert.match(result.err, /error CS1061: .*Customer has: Id, IsActive, Name\./);
});

test('code in a profile file runs before the script, and errors keep the script\'s line numbers', () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    fs.mkdirSync(path.join(dir, '.linqrunner'));
    fs.writeFileSync(path.join(dir, '.linqrunner', 'default.linq'), [
        `@project ${path.join(root, 'fixtures', 'TestApp')}`, '@host', '@namespace TestApp', '',
        '// what every script here starts with',
        'var tenant = "acme";',
        'string Greet(int id) => Services.GetRequiredService<GreetCustomerHandler>().Handle(new GreetCustomer(id));', '',
    ].join('\n'));
    const runIn = (script, args = []) => {
        const result = spawnSync('dotnet', [cli, '-', ...args], { input: script, encoding: 'utf8', cwd: dir, env });
        return { code: result.status, out: result.stdout.replace(/\r\n/g, '\n'), err: result.stderr };
    };

    assert.equal(runIn('tenant + ": " + Greet(1)').out, 'acme: hello from Development, Ada (Development)\n');
    const broken = runIn('var x = 1;\ntenant.Nope');
    assert.equal(broken.code, 1);
    assert.match(broken.err, /<stdin>\(2,8\): error CS1061/);
    // The second lookup of the project's output comes from the cache beside its intermediate files.
    assert.ok(fs.existsSync(path.join(root, 'fixtures', 'TestApp', 'obj', 'linqrunner.cache.json')));
    assert.equal(runIn('tenant', ['--no-profile']).code, 1);
});

test('-q leaves only the result: no rolled-back notice', () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    const args = ['-', '--project', path.join(root, 'fixtures', 'TestApp'), '--host', '--context', 'TestModel.TestDbContext',
        '--provider', 'sqlite', '--connection', `Data Source=${path.join(dir, 'quiet.sqlite')}`, '--rollback'];
    assert.match(run(args, 'Db.Database.EnsureCreated(); 1').err, /rolled back/);
    const quiet = run([...args, '-q'], '1');
    assert.equal(quiet.out, '1\n');
    assert.equal(quiet.err, '');
});

test('--rollback undoes what the script and the application services wrote', () => {
    const app = path.join(root, 'fixtures', 'TestApp');
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    const header = `@project ${app}\n@host\n@namespace TestModel\n@context TestModel.TestDbContext\n@provider sqlite\n@connection Data Source=${path.join(dir, 'rollback.sqlite')}\n`;
    const runIn = (body, args = []) => {
        const result = spawnSync('dotnet', [cli, '-', ...args], { input: header + body, encoding: 'utf8', cwd: dir, env });
        return { code: result.status, out: result.stdout.replace(/\r\n/g, '\n').trim(), err: result.stderr };
    };

    assert.equal(runIn('Db.Database.EnsureCreated(); Db.Customers.Count()').out, '3');

    const added = runIn('Db.Customers.Add(new Customer { Name = "Temp", IsActive = true }); Db.SaveChanges(); Db.Customers.Count()', ['--rollback']);
    assert.equal(added.code, 0, added.err);
    assert.equal(added.out, '4');
    assert.match(added.err, /rolled back/);
    assert.equal(runIn('Db.Customers.Count()').out, '3');

    // A script that fails part-way is rolled back too.
    const failed = runIn('Db.Customers.Add(new Customer { Name = "Temp" }); Db.SaveChanges(); throw new Exception("boom");', ['--rollback']);
    assert.equal(failed.code, 1);
    assert.equal(runIn('Db.Customers.Count()').out, '3');

    const noContext = run(['-', '--rollback'], '1');
    assert.equal(noContext.code, 2);
    assert.match(noContext.err, /Rollback needs a DbContext/);
});

test('--format markdown and csv render tables, objects and labels', () => {
    const script = 'Console.WriteLine("note");\nnew { A = 1, B = "x|y" }.Dump("one");\nnew[] { new { Name = "Ada", Note = "a,b" }, new { Name = "Bo", Note = "c" } }';
    const markdown = run(['-', '--format', 'markdown'], script);
    assert.equal(markdown.code, 0, markdown.err);
    assert.equal(markdown.out, [
        '```text', 'note', '```', '',
        '**one**', '',
        '| Property | Value |', '| --- | --- |', '| A | 1 |', '| B | x\\|y |', '',
        '| Name | Note |', '| --- | --- |', '| Ada | a,b |', '| Bo | c |', '',
        '_2 rows_', '',
    ].join('\n'));

    const csv = run(['-', '--format', 'csv'], 'new[] { new { Name = "Ada", Note = "a,b" }, new { Name = "Bo", Note = "c" } }');
    assert.equal(csv.out, 'Name,Note\nAda,"a,b"\nBo,c\n');

    const unknown = run(['-', '--format', 'yaml'], '1');
    assert.equal(unknown.code, 2);
    assert.match(unknown.err, /Unknown format 'yaml'/);
});

test('a profile file supplies settings to every script beneath it', () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    fs.mkdirSync(path.join(dir, '.linqrunner'));
    fs.mkdirSync(path.join(dir, 'scripts'));
    const app = path.join(root, 'fixtures', 'TestApp');
    fs.writeFileSync(path.join(dir, '.linqrunner', 'default.linq'),
        `@project ${app}\n@host\n@namespace TestApp\n@context TestModel.TestDbContext\n@provider sqlite\n@connection Data Source=${path.join(dir, 'profile.sqlite')}\n`);
    fs.writeFileSync(path.join(dir, '.linqrunner', 'prod.linq'), `@project ${app}\n@host\n@environment Production\n@namespace TestApp\n`);
    const runIn = (script, args = []) => {
        const result = spawnSync('dotnet', [cli, '-', ...args], { input: script, encoding: 'utf8', cwd: path.join(dir, 'scripts'), env });
        return { code: result.status, out: result.stdout.replace(/\r\n/g, '\n').trim(), err: result.stderr };
    };

    // default.linq applies on its own; the script overrides a single value.
    const inherited = runIn('Db.Database.EnsureCreated(); Services.GetRequiredService<GreetCustomerHandler>().Handle(new GreetCustomer(3))');
    assert.equal(inherited.code, 0, inherited.err);
    assert.equal(inherited.out, 'hello from Development, Grace (Development)');
    assert.ok(fs.existsSync(path.join(dir, 'profile.sqlite')));

    const named = runIn('@profile prod\nServices.GetRequiredService<IHostEnvironment>().EnvironmentName', ['--import', 'Microsoft.Extensions.Hosting']);
    assert.equal(named.out, 'Production', named.err);

    const none = runIn('Services', ['--no-profile']);
    assert.equal(none.code, 1);

    const missing = runIn('1', ['--profile', 'nope']);
    assert.equal(missing.code, 2);
    assert.match(missing.err, /Profile 'nope' not found/);
});

test('an assembly that does not exist is an error, not silently skipped', () => {
    const result = run(['-', '--assembly', path.join(root, 'no-such', 'Missing.dll')], '1 + 1');
    assert.equal(result.code, 2);
    assert.match(result.err, /Assembly not found: .*Missing\.dll/);
    assert.equal(result.out, '');
});

test('a script can supply its own settings with directives; options override them', (t) => {
    const fixture = path.join(root, 'fixtures', 'TestModel', 'bin', 'Debug', 'net9.0', 'TestModel.dll');
    if (!fs.existsSync(fixture)) {
        t.skip('fixture not built: dotnet build fixtures/TestModel');
        return;
    }
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    const script = path.join(dir, 'query.linq');
    fs.writeFileSync(script, [
        '// settings live in the script',
        `@assembly ${fixture}`,
        '@namespace TestModel',
        `@appsettings ${path.join(root, 'fixtures', 'TestModel', 'appsettings.json')}`,
        '@service TestModel.ServiceRegistration.AddTestModel',
        '@context TestModel.TestDbContext',
        '@provider sqlite',
        `@connection Data Source=${path.join(dir, 'directive.sqlite')}`,
        'Db.Database.EnsureCreated();',
        'var service = Services.GetRequiredService<CustomerService>();',
        'System.IO.Path.GetFileName(service.DataSource) + " " + service.SharesContextWith(Db) + " " + Db.Customers.Count()',
    ].join('\n'));

    const fromDirectives = run([script]);
    assert.equal(fromDirectives.code, 0, fromDirectives.err);
    assert.equal(fromDirectives.out, 'directive.sqlite True 3\n');

    const overridden = run([script, '--connection', `Data Source=${path.join(dir, 'option.sqlite')}`]);
    assert.equal(overridden.out, 'option.sqlite True 3\n');
});

test('a background process serves repeat runs, with the folder and environment of each caller', () => {
    const home = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-servers-'));
    const own = { LINQRUNNER_SERVER_HOME: home };
    const script = 'System.Console.Write(Environment.GetEnvironmentVariable("LINQRUNNER_TEST") ?? "unset"); Environment.CurrentDirectory';
    try {
        const first = run(['-', '-v', '-i', 'System.Xml'], script, { ...own, LINQRUNNER_TEST: 'one' });
        assert.match(first.err, /background process started/);
        assert.match(first.out, /^one\n.*Temp\n$/i);

        const second = run(['-', '-v', '-i', 'System.Xml'], script, own);
        assert.match(second.err, /background process reused/);
        assert.match(second.out, /^unset\n.*Temp\n$/i);

        // A script that ends the process takes the background process with it; that is reported, and the next run starts another.
        const ended = run(['-'], 'Environment.Exit(3);', own);
        assert.equal(ended.code, 2);
        assert.match(ended.err, /background process ended before the script finished/);
        assert.equal(run(['-'], '1 + 1', own).out, '2\n');

        assert.match(run(['server', 'status'], undefined, own).out, /pid \d+ +\d+ MB +1 runs/);
        assert.match(run(['server', 'stop'], undefined, own).out, /Stopped 1 background process\./);
        assert.equal(run(['server', 'status'], undefined, own).out, 'No background processes.\n');

        for (const off of [[['--no-server'], own], [[], { ...own, LINQRUNNER_NO_SERVER: '1' }]]) {
            const result = run(['-', '-v', ...off[0]], '1 + 1', off[1]);
            assert.equal(result.out, '2\n');
            assert.doesNotMatch(result.err, /background process/);
        }
        assert.equal(run(['server', 'status'], undefined, own).out, 'No background processes.\n');
    } finally {
        run(['server', 'stop'], undefined, own);
    }
});

test('a background process ends by itself when it has had no work', async () => {
    const own = { LINQRUNNER_SERVER_HOME: fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-servers-')), LINQRUNNER_SERVER_IDLE: '3' };
    assert.equal(run(['-'], '1 + 1', own).out, '2\n');
    assert.match(run(['server', 'status'], undefined, own).out, /pid \d+/);
    await new Promise(resolve => setTimeout(resolve, 6000));
    assert.equal(fs.readdirSync(own.LINQRUNNER_SERVER_HOME).length, 0);
});

test('a rebuilt project is picked up: the background process holding the old build is replaced', () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    fs.writeFileSync(path.join(dir, 'Lib.csproj'),
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>');
    const write = value => fs.writeFileSync(path.join(dir, 'Answer.cs'), `public static class Answer { public const string Value = "${value}"; }`);

    write('before');
    const before = run(['-', '--project', dir, '-v'], 'Answer.Value');
    assert.equal(before.code, 0, before.err);
    assert.equal(before.out, 'before\n');
    assert.match(run(['-', '--project', dir, '-v'], 'Answer.Value').err, /background process reused/);

    write('after');
    const after = run(['-', '--project', dir, '-v'], 'Answer.Value');
    assert.equal(after.out, 'after\n');
    assert.match(after.err, /background process started/);
});

test('an empty result says when a query filter applies or the columns are unknown, also under -q', (t) => {
    const fixtureDir = path.join(root, 'fixtures', 'TestModel');
    const fixture = path.join(fixtureDir, 'bin', 'Debug', 'net9.0', 'TestModel.dll');
    if (!fs.existsSync(fixture)) {
        t.skip('fixture not built: dotnet build fixtures/TestModel');
        return;
    }
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'linqrunner-cli-'));
    const header = [
        `@assembly ${fixture}`,
        '@context TestModel.TestDbContext',
        '@provider sqlite',
        `@connection Data Source=${path.join(dir, 'hints.sqlite')}`,
        'Db.Database.EnsureCreated();',
    ].join('\n') + '\n';

    const filtered = run(['-', '-q'], header + 'Db.Notes.Where(note => note.Id < 0).ToList().Dump("none");\nDb.Customers.Where(c => c.Id < 0).ToList()');
    assert.equal(filtered.code, 0, filtered.err);
    assert.equal(filtered.err, 'note: none: 0 rows, and a global query filter applies to Note. --bypass-query-filters runs the query without it.\n');

    const bypassed = run(['-', '--bypass-query-filters'], header + 'Db.Notes.Where(note => note.Id < 0).Select(note => new { note.Id }).ToList()');
    assert.match(bypassed.err, /note: 0 rows even with the global query filter on Note bypassed\./);

    const untyped = run(['-'], 'new List<object>()');
    assert.match(untyped.err, /note: 0 rows, and the element type is object, so the columns are unknown\./);

    assert.equal(run(['-'], header + 'Db.Notes.ToList()').err, '');
    assert.match(run(['-', '-v', '--no-profile'], '1').err, /^profile none$/m);
});

test('the Claude plugin carries the same version as the tool', () => {
  const project = fs.readFileSync(path.join(root, 'cli', 'LinqRunner.Cli', 'LinqRunner.Cli.csproj'), 'utf8');
  const plugin = JSON.parse(fs.readFileSync(path.join(root, 'skill', '.claude-plugin', 'plugin.json'), 'utf8'));
  assert.equal(plugin.version, /<Version>(.*)<\/Version>/.exec(project)[1]);
});
