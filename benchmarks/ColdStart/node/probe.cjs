const { Command, InvalidArgumentError } = require('commander');

function integer(value) {
  const result = Number(value);
  if (!Number.isSafeInteger(result) || !value.trim()) {
    throw new InvalidArgumentError('Expected an integer.');
  }
  return result;
}

function decimal(value) {
  const result = Number(value);
  if (!Number.isFinite(result) || !value.trim()) {
    throw new InvalidArgumentError('Expected a number.');
  }
  return result;
}

const app = new Command();
const probe = app.command('probe');

probe.command('run')
  .requiredOption('--text <text>')
  .action(({ text }) => {
    process.exitCode = text === 'hello world' ? 5 : 3;
  });

probe.command('batch').command('run')
  .requiredOption('--source <file>')
  .requiredOption('--target <file>')
  .requiredOption('--format <format>')
  .requiredOption('--jobs <count>', '', integer)
  .requiredOption('--retries <count>', '', integer)
  .requiredOption('--limit <count>', '', integer)
  .requiredOption('--ratio <ratio>', '', decimal)
  .requiredOption('--timeout <seconds>', '', integer)
  .option('--verbose')
  .option('--force')
  .action((opts) => {
    const valid = opts.source === 'input file.csv' && opts.target === 'output file.json'
      && opts.format === 'json' && opts.jobs === 8 && opts.retries === 3
      && opts.limit === 5000000000 && opts.ratio === 0.75 && opts.timeout === 120
      && opts.verbose && opts.force;
    process.exitCode = valid ? 7 : 3;
  });

app.parse();
