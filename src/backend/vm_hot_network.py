"""Private control path for a per-adapter hot network relay."""
import subprocess
import time
import uuid
from vm_runtime import ProcessWatcher
from vm_stands import identifier
from vm_switch import Manager, SwitchError, pipe_call


class RelayOutcomeUnknown(SwitchError):
    """The controller must reconcile the observed route before issuing another move."""


class RelayControl(Manager):
    pipe_prefix = 'qemum-relay-'

    def launch(self, port, persist, *, temporary_nic=False):
        digest=self.verify()
        run=uuid.uuid4().hex
        folder=self.root/'stand-runtime'/'active'
        self.safe(folder)
        folder.mkdir(parents=True,exist_ok=True)
        marker=folder/(run+'.relay.lock')
        self.safe(marker)
        record=dict(protocol=1,run_id=run,pipe=self.pipe_prefix+run,port=port,
                    executable=str(self.helper.resolve()),sha256=digest,pending=True)
        persist(record)
        child=subprocess.Popen([str(self.helper),'--nic-relay' if temporary_nic else '--relay',run,str(port),str(marker)],
                               stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,
                               creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
        try:
            watcher=ProcessWatcher(child.pid)
            try:record.update(pid=child.pid,created=watcher.creation_time,pending=False)
            finally:watcher.close()
            persist(record)
            deadline=time.monotonic()+6
            while True:
                try:
                    self.status(record)
                    return record
                except SwitchError:
                    if child.poll() is not None or time.monotonic()>=deadline:raise
                    time.sleep(.05)
        except BaseException:
            # This child has never been authorized for a guest.
            if child.poll() is None:child.kill()
            child.wait(timeout=5)
            raise

    def _command(self, record, action, **args):
        if not self.check(record):
            raise SwitchError('Сетевой помощник завершился.', 'connection')
        value = pipe_call(record, dict(action=action, **args))
        valid = isinstance(value, dict) and value.get('port') == record.get('port')
        state = value.get('route') if valid else None
        if not isinstance(state, dict) or type(state.get('epoch')) is not int or state['epoch'] < 0:
            raise SwitchError('Некорректное состояние сетевого помощника.', 'protocol')
        try:
            identifier(state.get('operation'))
        except ValueError as error:
            raise SwitchError('Некорректный идентификатор сетевого перехода.', 'protocol') from error
        return value

    def status(self, record):
        return self._command(record, 'status')['route']

    def authorize(self, record, identity):
        return self._command(record, 'authorize', pid=identity['pid'], created=identity['created'])['route']

    def move(self, record, operation, epoch, destination):
        """Apply a caller-reserved endpoint and reconcile a lost control response."""
        operation = identifier(operation)
        if type(epoch) is not int or epoch < 0:
            raise ValueError('Некорректная версия подключения.')
        try:
            reply = self._command(record, 'relay-move', operation=operation,
                                  epoch=epoch, target=destination)
            if reply.get('result') not in ('applied', 'already-applied') or not self._matches(
                    reply['route'], operation, epoch, destination):
                raise SwitchError('Помощник вернул неподтверждённое сетевое подключение.', 'protocol')
        except (OSError, SwitchError):
            try:
                observed = self.status(record)
            except (OSError, SwitchError) as error:
                raise RelayOutcomeUnknown('Не удалось сверить новое сетевое подключение.', 'connection') from error
            if self._matches(observed, operation, epoch, destination):
                return observed
            if observed['epoch'] == epoch and observed['operation'] != operation:
                raise
            raise RelayOutcomeUnknown('Сетевое подключение изменилось. Нужна сверка состояния.', 'protocol')
        return reply['route']

    @staticmethod
    def _matches(state, operation, old_epoch, destination):
        return (state['epoch'] == old_epoch + 1 and state['operation'] == operation
                and state.get('target') == destination)
