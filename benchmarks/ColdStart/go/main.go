package main

import (
	"fmt"
	"os"
	"runtime"

	"github.com/spf13/cobra"
)

func main() {
	if os.Getenv("SUPERCLI_BENCH_ALLOC") != "1" {
		os.Exit(run())
	}

	var before, after runtime.MemStats
	runtime.ReadMemStats(&before)
	code := run()
	runtime.ReadMemStats(&after)
	fmt.Println(after.TotalAlloc - before.TotalAlloc)
	os.Exit(code)
}

func run() int {
	root := &cobra.Command{Use: "cli"}
	probe := &cobra.Command{Use: "probe"}
	batch := &cobra.Command{Use: "batch"}
	exit := 3

	simple := &cobra.Command{Use: "run", Args: cobra.NoArgs}
	text := simple.Flags().String("text", "", "Input text")
	if err := simple.MarkFlagRequired("text"); err != nil {
		panic(err)
	}
	simple.Run = func(_ *cobra.Command, _ []string) {
		if *text == "hello world" {
			exit = 5
		}
	}

	complex := &cobra.Command{Use: "run", Args: cobra.NoArgs}
	flags := complex.Flags()
	source := flags.String("source", "", "Input file")
	target := flags.String("target", "", "Output file")
	format := flags.String("format", "", "Output format")
	jobs := flags.Int32("jobs", 0, "Job count")
	retries := flags.Int32("retries", 0, "Retry count")
	limit := flags.Int64("limit", 0, "Size limit")
	ratio := flags.Float64("ratio", 0, "Ratio")
	timeout := flags.Int32("timeout", 0, "Timeout")
	verbose := flags.Bool("verbose", false, "Verbose output")
	force := flags.Bool("force", false, "Force overwrite")
	for _, name := range []string{"source", "target", "format", "jobs", "retries", "limit", "ratio", "timeout"} {
		if err := complex.MarkFlagRequired(name); err != nil {
			panic(err)
		}
	}
	complex.Run = func(_ *cobra.Command, _ []string) {
		if *source == "input file.csv" && *target == "output file.json" && *format == "json" &&
			*jobs == 8 && *retries == 3 && *limit == 5_000_000_000 && *ratio == 0.75 &&
			*timeout == 120 && *verbose && *force {
			exit = 7
		}
	}

	root.AddCommand(probe)
	probe.AddCommand(simple, batch)
	batch.AddCommand(complex)
	if err := root.Execute(); err != nil {
		return 1
	}
	return exit
}
