#!/usr/bin/env node
// The `beancode` command: runs the BeanCode program installed for this platform with the same arguments and terminal.
import { spawn } from "node:child_process";
import { findBinary } from "../dist/binary.js";

let binary;
try {
  binary = findBinary();
} catch (error) {
  console.error(`beancode: ${error.message}`);
  process.exit(1);
}

// The program owns the terminal (its interactive interface reads keys in raw mode), so it shares this process's stdio.
// PWD tells the macOS app build (which starts inside its bundle) which folder the command was typed in.
const child = spawn(binary, process.argv.slice(2), { stdio: "inherit", windowsHide: false, env: { ...process.env, PWD: process.cwd() } });

// Ctrl+C and the like reach the whole process group; the program handles them. This process only waits for it.
for (const signal of ["SIGINT", "SIGTERM", "SIGHUP", "SIGQUIT"]) {
  process.on(signal, () => {
    if (signal !== "SIGINT" && child.exitCode === null) child.kill(signal);
  });
}

child.on("error", (error) => {
  console.error(`beancode: could not start ${binary}: ${error.message}`);
  process.exit(1);
});
child.on("exit", (code, signal) => {
  if (signal) process.kill(process.pid, signal);
  else process.exit(code ?? 0);
});
