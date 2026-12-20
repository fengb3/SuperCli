use clap::{Args, Parser, Subcommand};
use std::process::ExitCode;

#[derive(Parser)]
enum Cli {
    #[command(subcommand)]
    Probe(Probe),
}

#[derive(Subcommand)]
enum Probe {
    Run {
        #[arg(long)]
        text: String,
    },
    #[command(subcommand)]
    Batch(Batch),
}

#[derive(Subcommand)]
enum Batch {
    Run(BatchOptions),
}

#[derive(Args)]
struct BatchOptions {
    #[arg(long)]
    source: String,
    #[arg(long)]
    target: String,
    #[arg(long)]
    format: String,
    #[arg(long)]
    jobs: i32,
    #[arg(long)]
    retries: i32,
    #[arg(long)]
    limit: i64,
    #[arg(long)]
    ratio: f64,
    #[arg(long)]
    timeout: i32,
    #[arg(long)]
    verbose: bool,
    #[arg(long)]
    force: bool,
}

impl BatchOptions {
    fn matches_expected(&self) -> bool {
        self.source == "input file.csv"
            && self.target == "output file.json"
            && self.format == "json"
            && self.jobs == 8
            && self.retries == 3
            && self.limit == 5_000_000_000
            && self.ratio == 0.75
            && self.timeout == 120
            && self.verbose
            && self.force
    }
}

fn main() -> ExitCode {
    let Cli::Probe(command) = Cli::parse();
    match command {
        Probe::Run { text } if text == "hello world" => ExitCode::from(5),
        Probe::Batch(Batch::Run(options)) if options.matches_expected() => ExitCode::from(7),
        _ => ExitCode::from(3),
    }
}
