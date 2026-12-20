import click


@click.group()
def cli():
    pass


@cli.group()
def probe():
    pass


@probe.command("run")
@click.option("--text", required=True)
def simple(text):
    raise SystemExit(5 if text == "hello world" else 3)


@probe.group()
def batch():
    pass


@batch.command("run")
@click.option("--source", required=True)
@click.option("--target", required=True)
@click.option("--format", "output_format", required=True)
@click.option("--jobs", type=int, required=True)
@click.option("--retries", type=int, required=True)
@click.option("--limit", type=int, required=True)
@click.option("--ratio", type=float, required=True)
@click.option("--timeout", type=int, required=True)
@click.option("--verbose", is_flag=True)
@click.option("--force", is_flag=True)
def complex_run(source, target, output_format, jobs, retries, limit, ratio, timeout, verbose, force):
    valid = (
        source == "input file.csv"
        and target == "output file.json"
        and output_format == "json"
        and jobs == 8
        and retries == 3
        and limit == 5000000000
        and ratio == 0.75
        and timeout == 120
        and verbose
        and force
    )
    raise SystemExit(7 if valid else 3)


if __name__ == "__main__":
    cli()
