# Running the real ECFD: checklist (Windows and macOS)

Use this before any test whose result you want to trust. If you skip a step, ECFD still starts, but the
dashboard shows a red or orange banner saying what is missing. **A test run with a banner showing is not a test
of ECFD.**

## 1. Install once

* .NET 8 SDK, Python 3.10+, Node.js 20+, Git.
* Clone the repository and open a terminal in it.
* Python environment for the rule service and the AI analyst (both need only FastAPI):

  macOS / Linux:
  ```bash
  python3 -m venv .venv
  .venv/bin/pip install -r ml/nlp/requirements.txt
  ```
  Windows (PowerShell):
  ```powershell
  python -m venv .venv
  .venv\Scripts\pip install -r ml/nlp/requirements.txt
  ```
* Dashboard: `npm --prefix frontend install`

## 2. Get the two private files

Ask the backend lead. They are sent privately, **never committed, never posted in a group chat**: they contain
addresses that spend our GPU credits and an API key that spends money.

| File | Where it goes | What it holds |
|---|---|---|
| `appsettings.Local.json` | `backend/ECFD.Api/` | Speech-to-text address, analyst address, voice-check address; PBX settings for live calls |
| `.env` | repository root | `LLM_PROVIDER` and the matching API key for the AI analyst |

The shape of `appsettings.Local.json` (the real values come from the backend lead):
```json
{
  "MlServices": {
    "AsrUrl": "<private speech-to-text URL>",
    "AnalystUrl": "http://localhost:8003",
    "AntiSpoofUrl": "<private voice-check URL>"
  },
  "Asterisk": {
    "Enabled": false
  }
}
```
For live phone calls, `Asterisk` also needs `Enabled: true`, `AriUrl` (the PBX machine's address) and
`MediaHost` (this machine's address on the same network); see `ECFD_Mac_Setup_Steps.pdf` for the PBX part.

`.env` must set `LLM_PROVIDER=anthropic` with `ANTHROPIC_API_KEY` for real tests: Claude Sonnet is the model ECFD
was evaluated with. Groq or Gemini work, but the dashboard shows an orange banner because they are weaker.

### Who counts as "inside the company"
ECFD treats every extension that is not listed as internal as an **outside line**. In the lab, list the extensions
that play colleagues in `appsettings.Local.json`:
```json
"Asterisk": { "EmployeeExtensions": ["1001"], "InternalExtensions": ["1001", "1002"] }
```
* Testing a **real colleague** (for example IT calling about a ticket): put the caller's extension in
  `InternalExtensions`. ECFD should stay quiet.
* Testing an **outside attacker** who claims to be IT: leave the caller's extension out. ECFD tells the employee to
  verify, and alerts only if the caller asks for a code, a password, remote access or a secret transfer.

The AI checks callers against the company directory in `ml/brain/policies/default.directory.md` (fictional "Nile
Freight" staff: who works in IT, finance, the CEO, approved outside providers). Edit it to match the test scenario.

## 3. Start ECFD (four terminals, in this order)

| # | What | macOS / Linux | Windows |
|---|---|---|---|
| 1 | Rule service (8002) | `.venv/bin/python -m uvicorn app:app --app-dir ml/nlp --port 8002` | `.venv\Scripts\python -m uvicorn app:app --app-dir ml/nlp --port 8002` |
| 2 | AI analyst (8003) | `.venv/bin/python -m uvicorn app:app --app-dir ml/brain --port 8003` | `.venv\Scripts\python -m uvicorn app:app --app-dir ml/brain --port 8003` |
| 3 | Backend (5000) | `dotnet run --project backend/ECFD.Api/ECFD.Api.csproj --urls http://localhost:5000` | same |
| 4 | Dashboard (3000) | `npm --prefix frontend run dev` | same |

## 4. Check before you test

1. The backend's first lines include `ECFD engines: Mode REAL`. If it says `RULES_ONLY` or `DEMO`, stop and fix
   the step it names.
2. Open http://localhost:3000. **There must be no red or orange banner at the top.**
3. The first speech-to-text request can take about a minute while the GPU wakes up; after that about 1 s per sentence.

## 5. What the modes mean

| Mode | What runs | Judge detection with it? |
|---|---|---|
| `REAL` | Speech-to-text, rules, AI analyst (and the voice check if configured) | Yes |
| `RULES_ONLY` | No AI analyst: negated or harmless sentences cannot be corrected | No |
| `DEMO` | Fake speech-to-text and a fixed word list (`--MlServices:UseMocks=true`) | No, interface only |

## 6. When a normal call alerts

1. Check the mode first (step 4). Most "it alerted on a normal call" reports come from `DEMO` or `RULES_ONLY`.
2. In `REAL` mode, note the exact sentence that raised the alert and send it to the NLP track with the call's
   record from `backend/ECFD.Api/call-logs/calls.jsonl` (that file stays local: it contains transcripts).
3. Mark the call as a false alarm: `POST /api/calls/{id}/feedback` (Swagger at http://localhost:5000/swagger).
