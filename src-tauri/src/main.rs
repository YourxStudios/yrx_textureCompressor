#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use rayon::prelude::*;
use serde_json::{json, Value};
use std::{
    path::{Path, PathBuf},
    process::Stdio,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
};
use tauri::{Emitter, Manager, State};
use tokio::{
    io::{AsyncBufReadExt, AsyncWriteExt, BufReader},
    process::{ChildStdin, Command},
};
use walkdir::{DirEntry, WalkDir};

#[derive(Default)]
struct ProcessState {
    active: bool,
    cancel_requested: Option<Arc<AtomicBool>>,
    worker_stdin: Option<ChildStdin>,
}

#[tauri::command]
async fn start_processing(
    app: tauri::AppHandle,
    state: State<'_, Arc<Mutex<ProcessState>>>,
    input_folder: String,
    output_folder: String,
) -> Result<(), String> {
    let input = PathBuf::from(input_folder)
        .canonicalize()
        .map_err(|error| format!("Cannot access input folder: {error}"))?;
    if !input.is_dir() {
        return Err("Input path is not a folder.".into());
    }

    let output = PathBuf::from(output_folder);
    std::fs::create_dir_all(&output)
        .map_err(|error| format!("Cannot create output folder: {error}"))?;
    let output = output
        .canonicalize()
        .map_err(|error| format!("Cannot access output folder: {error}"))?;
    if same_path(&input, &output) {
        return Err("The output folder must be different from the input folder.".into());
    }

    let cancellation = Arc::new(AtomicBool::new(false));
    {
        let mut process = state
            .lock()
            .map_err(|_| "Processing state is unavailable.".to_string())?;
        if process.active {
            return Err("A processing run is already active.".into());
        }
        process.active = true;
        process.cancel_requested = Some(cancellation.clone());
        process.worker_stdin = None;
    }

    emit(
        &app,
        json!({ "type": "log", "level": "info", "message": "Scanning folders..." }),
    );

    let scan_input = input.clone();
    let scan_output = output.clone();
    let scan_cancellation = cancellation.clone();
    let (files, scan_warnings) = match tauri::async_runtime::spawn_blocking(move || {
        scan_assets(&scan_input, &scan_output, &scan_cancellation)
    })
    .await
    {
        Ok(Ok(files)) => files,
        Ok(Err(error)) => {
            finish_state(&state);
            emit(
                &app,
                json!({ "type": "fatal", "level": "error", "message": error }),
            );
            return Err(error);
        }
        Err(error) => {
            let message = format!("Folder scan failed: {error}");
            finish_state(&state);
            emit(
                &app,
                json!({ "type": "fatal", "level": "error", "message": message }),
            );
            return Err(message);
        }
    };
    for warning in scan_warnings {
        emit(
            &app,
            json!({ "type": "log", "level": "warning", "message": warning }),
        );
    }

    if cancellation.load(Ordering::Acquire) {
        finish_state(&state);
        emit(
            &app,
            json!({
                "type": "completed",
                "level": "warning",
                "message": "Processing cancelled before the worker started.",
                "totalFiles": files.len(),
                "processedFiles": 0,
                "cancelled": true,
                "outputFolder": output
            }),
        );
        return Ok(());
    }

    emit(
        &app,
        json!({
            "type": "scanComplete",
            "level": "info",
            "message": format!("Found {} supported files.", files.len()),
            "totalFiles": files.len()
        }),
    );

    let worker_path = match resolve_worker(&app) {
        Ok(path) => path,
        Err(error) => {
            finish_state(&state);
            emit(
                &app,
                json!({ "type": "fatal", "level": "error", "message": error }),
            );
            return Err(error);
        }
    };

    let manifest = match serde_json::to_vec(
        &files
            .iter()
            .map(|path| path.to_string_lossy())
            .collect::<Vec<_>>(),
    ) {
        Ok(manifest) => manifest,
        Err(error) => {
            let message = format!("Could not encode file manifest: {error}");
            finish_state(&state);
            emit(
                &app,
                json!({ "type": "fatal", "level": "error", "message": message }),
            );
            return Err(message);
        }
    };
    let mut child = match Command::new(&worker_path)
        .arg("--run")
        .arg(&input)
        .arg(&output)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true)
        .spawn()
    {
        Ok(child) => child,
        Err(error) => {
            let message = format!("Could not start texture worker '{}': {error}", worker_path.display());
            finish_state(&state);
            emit(
                &app,
                json!({ "type": "fatal", "level": "error", "message": message }),
            );
            return Err(message);
        }
    };

    let mut stdin = match child.stdin.take() {
        Some(stdin) => stdin,
        None => {
            let message = "Texture worker stdin is unavailable.".to_string();
            finish_state(&state);
            emit(
                &app,
                json!({ "type": "fatal", "level": "error", "message": message }),
            );
            return Err(message);
        }
    };
    if let Err(error) = async {
        stdin.write_all(&manifest).await?;
        stdin.write_all(b"\n").await?;
        stdin.flush().await
    }
    .await
    {
        let message = format!("Could not send file manifest to worker: {error}");
        finish_state(&state);
        emit(
            &app,
            json!({ "type": "fatal", "level": "error", "message": message }),
        );
        return Err(message);
    }

    let cancellation_stdin = {
        let mut process = state
            .lock()
            .map_err(|_| "Processing state is unavailable.".to_string())?;
        process.worker_stdin = Some(stdin);
        if cancellation.load(Ordering::Acquire) {
            process.worker_stdin.take()
        } else {
            None
        }
    };
    if let Some(mut stdin) = cancellation_stdin {
        stdin
            .write_all(b"cancel\n")
            .await
            .map_err(|error| format!("Could not signal cancellation: {error}"))?;
        stdin
            .flush()
            .await
            .map_err(|error| format!("Could not flush cancellation request: {error}"))?;
    }

    let stdout = match child.stdout.take() {
        Some(stdout) => stdout,
        None => {
            let message = "Texture worker stdout is unavailable.".to_string();
            finish_state(&state);
            return Err(message);
        }
    };
    let stderr = match child.stderr.take() {
        Some(stderr) => stderr,
        None => {
            let message = "Texture worker stderr is unavailable.".to_string();
            finish_state(&state);
            return Err(message);
        }
    };
    let app_for_stdout = app.clone();
    let stdout_task = tauri::async_runtime::spawn(async move {
        let mut lines = BufReader::new(stdout).lines();
        let mut completion = None;
        while let Ok(Some(line)) = lines.next_line().await {
            match serde_json::from_str::<Value>(&line) {
                Ok(event) if event.get("type").and_then(Value::as_str) == Some("completed") => {
                    completion = Some(event);
                }
                Ok(event) => emit(&app_for_stdout, event),
                Err(error) => emit(
                    &app_for_stdout,
                    json!({
                        "type": "log",
                        "level": "warning",
                        "message": format!("Invalid worker event ({error}): {line}")
                    }),
                ),
            }
        }
        completion
    });

    let app_for_stderr = app.clone();
    let stderr_task = tauri::async_runtime::spawn(async move {
        let mut lines = BufReader::new(stderr).lines();
        while let Ok(Some(line)) = lines.next_line().await {
            emit(
                &app_for_stderr,
                json!({ "type": "log", "level": "warning", "message": line }),
            );
        }
    });

    let state_for_task = Arc::clone(state.inner());
    let app_for_task = app.clone();
    tauri::async_runtime::spawn(async move {
        let status = child.wait().await;
        let completion = stdout_task.await.ok().flatten();
        let _ = stderr_task.await;
        finish_state_arc(&state_for_task);

        match status {
            Ok(status) if status.success() => match completion {
                Some(event) => emit(&app_for_task, event),
                None => emit(
                    &app_for_task,
                    json!({
                        "type": "fatal",
                        "level": "error",
                        "message": "Texture worker exited without a completion summary."
                    }),
                ),
            },
            Ok(status) => emit(
                &app_for_task,
                json!({
                    "type": "fatal",
                    "level": "error",
                    "message": format!("Texture worker exited with status {status}.")
                }),
            ),
            Err(error) => emit(
                &app_for_task,
                json!({
                    "type": "fatal",
                    "level": "error",
                    "message": format!("Could not wait for texture worker: {error}")
                }),
            ),
        }
    });

    Ok(())
}

#[tauri::command]
async fn cancel_processing(state: State<'_, Arc<Mutex<ProcessState>>>) -> Result<(), String> {
    let (cancellation, stdin) = {
        let mut process = state
            .lock()
            .map_err(|_| "Processing state is unavailable.".to_string())?;
        if !process.active {
            return Ok(());
        }
        (
            process.cancel_requested.clone(),
            process.worker_stdin.take(),
        )
    };

    if let Some(flag) = cancellation {
        flag.store(true, Ordering::Release);
    }
    if let Some(mut stdin) = stdin {
        stdin
            .write_all(b"cancel\n")
            .await
            .map_err(|error| format!("Could not signal cancellation: {error}"))?;
        stdin
            .flush()
            .await
            .map_err(|error| format!("Could not flush cancellation request: {error}"))?;
    }
    Ok(())
}

#[tauri::command]
fn open_output_folder(path: String) -> Result<(), String> {
    let folder = PathBuf::from(path)
        .canonicalize()
        .map_err(|error| format!("Cannot access output folder: {error}"))?;
    if !folder.is_dir() {
        return Err("Output path is not a folder.".into());
    }

    #[cfg(target_os = "windows")]
    {
        std::process::Command::new("explorer.exe")
            .arg(folder)
            .spawn()
            .map(|_| ())
            .map_err(|error| format!("Could not open output folder: {error}"))
    }
    #[cfg(not(target_os = "windows"))]
    {
        Err("Opening the output folder is supported only on Windows.".into())
    }
}

fn scan_assets(
    input: &Path,
    output: &Path,
    cancellation: &AtomicBool,
) -> Result<(Vec<PathBuf>, Vec<String>), String> {
    let output_is_nested = same_or_child_path(output, input);
    let entries: Vec<_> = WalkDir::new(input)
        .follow_links(false)
        .into_iter()
        .filter_entry(|entry| {
            !cancellation.load(Ordering::Acquire)
                && (!output_is_nested
                || !same_or_child_path(entry.path(), output)
                || same_path(entry.path(), input))
        })
        .par_bridge()
        .collect();

    let mut files = Vec::new();
    let mut warnings = Vec::new();
    for entry in entries {
        match entry {
            Ok(entry) if entry.file_type().is_file() && is_supported_asset(&entry) => {
                files.push(entry.into_path());
            }
            Ok(_) => {}
            Err(error) => {
                warnings.push(format!("Folder scan warning: {error}"));
            }
        }
    }
    files.par_sort_unstable_by(|left, right| {
        left.to_string_lossy()
            .to_lowercase()
            .cmp(&right.to_string_lossy().to_lowercase())
    });
    Ok((files, warnings))
}

fn is_supported_asset(entry: &DirEntry) -> bool {
    entry
        .path()
        .extension()
        .and_then(|extension| extension.to_str())
        .is_some_and(|extension| {
            matches!(
                extension.to_ascii_lowercase().as_str(),
                "ydr" | "ydd" | "yft" | "ytd"
            )
        })
}

fn same_path(left: &Path, right: &Path) -> bool {
    normalized_path(left) == normalized_path(right)
}

fn same_or_child_path(path: &Path, parent: &Path) -> bool {
    let path = normalized_path(path);
    let parent = normalized_path(parent);
    path == parent || path.starts_with(&(parent + "\\"))
}

fn normalized_path(path: &Path) -> String {
    path.to_string_lossy()
        .replace('/', "\\")
        .trim_end_matches('\\')
        .to_lowercase()
}

fn resolve_worker(app: &tauri::AppHandle) -> Result<PathBuf, String> {
    let bundled = app
        .path()
        .resource_dir()
        .map_err(|error| format!("Could not resolve app resource directory: {error}"))?
        .join("worker")
        .join("TextureWorker.exe");
    if bundled.is_file() {
        return Ok(bundled);
    }

    let development = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("..")
        .join("worker")
        .join("publish")
        .join("TextureWorker.exe");
    if development.is_file() {
        return Ok(development);
    }

    Err(format!(
        "Texture worker was not found. Expected it at '{}' or '{}'.",
        bundled.display(),
        development.display()
    ))
}

fn emit(app: &tauri::AppHandle, payload: Value) {
    if let Err(error) = app.emit("processing-event", payload) {
        eprintln!("Could not emit processing event: {error}");
    }
}

fn finish_state(state: &State<'_, Arc<Mutex<ProcessState>>>) {
    finish_state_arc(state.inner());
}

fn finish_state_arc(state: &Arc<Mutex<ProcessState>>) {
    if let Ok(mut process) = state.lock() {
        process.active = false;
        process.cancel_requested = None;
        process.worker_stdin = None;
    }
}

fn main() {
    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .manage(Arc::new(Mutex::new(ProcessState::default())))
        .invoke_handler(tauri::generate_handler![
            start_processing,
            cancel_processing,
            open_output_folder
        ])
        .run(tauri::generate_context!())
        .expect("error while running the YRX Texture Optimizer");
}
