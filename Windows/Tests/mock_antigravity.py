"""In-memory loopback endpoint used only by the Windows transport fixtures."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import threading
import uuid


class LocalAntigravity:
    models = {
        'gemini-helium-medium': 'MODEL_HELIUM_MEDIUM',
        'gemini-4-carbon-medium': 'MODEL_CARBON_MEDIUM',
        'gemini-4-carbon-high': 'MODEL_CARBON_HIGH',
        'gemini-4-hydrogen-high': 'MODEL_HYDROGEN_HIGH',
    }

    def __init__(self, project):
        self.project = project
        self.steps = {}
        self.running = set()
        self.titles = {}
        self.calls = []
        self.deliveries = []
        self.reply = '{"joined":true}'
        self.actual_model = None
        self.lock = threading.Lock()
        self.service = ThreadingHTTPServer(('127.0.0.1', 0), self.Handler)
        self.service.fixture = self
        self.thread = threading.Thread(target=self.service.serve_forever, daemon=True)
        self.thread.start()

    @property
    def address(self):
        return '127.0.0.1:' + str(self.service.server_port)

    def close(self):
        self.service.shutdown()
        self.service.server_close()
        self.thread.join(3)

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            if 'local-only' not in (self.headers.get('x-antigravity-csrf-token'),
                                    self.headers.get('x-codeium-csrf-token')):
                return self.send_error(403)
            req = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
            with self.server.fixture.lock:
                result = self.server.fixture.respond(self.path.rsplit('/', 1)[-1], req)
            if result is None:
                return self.send_error(404)
            content = json.dumps(result).encode()
            self.send_response(200)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(content)))
            self.end_headers()
            self.wfile.write(content)

    def respond(self, method, req):
        self.calls.append((method, req))
        if method == 'GetCascadeModelConfigData':
            return dict(clientModelConfigs=[dict(modelId=name, modelOrAlias=dict(model=wire))
                                            for name, wire in self.models.items()])
        if method == 'GetUserQuotaSummary':
            return dict(summary=dict(groups=[dict(displayName='Gemini Models', buckets=[
                dict(displayName='Weekly Limit Remaining', remainingFraction=0.75)])]))
        target = req.get('conversationId') or req.get('cascadeId')
        if method == 'CreateConversation':
            if req['projectId'] != self.project or req['model'] not in self.models:
                return None
            target = str(uuid.uuid4())
            self.titles[target] = req['title']
        if method in ('CreateConversation', 'GetConversation'):
            return dict(conversation=dict(id=target, metadata=dict(projectId=self.project),
                        state=dict(runState='RUN_STATE_RUNNING' if target in self.running else 'RUN_STATE_IDLE'),
                        annotations=dict(title=self.titles.get(target, ''))))
        if method == 'UpdateConversationAnnotations':
            return {}
        steps = self.steps.setdefault(target, [])
        if method == 'GetConversationMetadata':
            return dict(numSteps=len(steps))
        if method == 'GetCascadeTrajectorySteps':
            return dict(steps=steps[req['stepOffset']:])
        if method == 'SendUserCascadeMessage':
            model = req['cascadeConfig']['plannerConfig']['requestedModel']['model']
            if model not in self.models.values():
                return None
            self.deliveries.append(req)
            reply = self.reply(req['items'][0]['text']) if callable(self.reply) else self.reply
            steps.append(dict(userInput=dict(clientMessageId=req['clientMessageId'], items=req['items'])))
            if isinstance(reply, list):
                steps.extend(reply)
            else:
                steps.append(dict(plannerResponse=dict(response=reply),
                                  metadata=dict(generatorModel=self.actual_model or model)))
            return {}
        return None
