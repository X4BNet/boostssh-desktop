// Linux/glibc 2.34+. Keep libc's opaque spawn types on the native side.
// No managed code, callbacks or application logic runs in a forked child.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <spawn.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/wait.h>
#include <unistd.h>

int pty_start(const char *file, const char *home, char *arg1, char *arg2,
              char *environment, int *master, pid_t *pid)
{
    int fd = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC | O_NONBLOCK);
    if (fd < 0) return errno;

    char slave[128];
    struct winsize size = { .ws_row = 28, .ws_col = 90 };
    int error = 0;
    if (grantpt(fd) || unlockpt(fd) || ioctl(fd, TIOCSWINSZ, &size)) {
        error = errno;
        goto failed;
    }
    if ((error = ptsname_r(fd, slave, sizeof(slave)))) goto failed;

    // The runtime supplies a double-NUL-terminated block for this child only.
    size_t count = 0;
    for (char *p = environment; *p; p += strlen(p) + 1) ++count;
    char **envp = calloc(count + 1, sizeof(char *));
    if (!envp) {
        error = ENOMEM;
        goto failed;
    }
    for (size_t i = 0; i < count; ++i) {
        envp[i] = environment;
        environment += strlen(environment) + 1;
    }
    char *argv[] = { (char *)file, arg1, arg2, NULL };

    posix_spawnattr_t attr;
    posix_spawn_file_actions_t actions;
    if ((error = posix_spawnattr_init(&attr))) goto free_env;
    if ((error = posix_spawn_file_actions_init(&actions))) goto free_attr;

    // Opening the slave *after* setsid makes it the controlling terminal.
    sigset_t defaults, mask;
    sigfillset(&defaults);
    sigemptyset(&mask);
    if (!(error = posix_spawnattr_setflags(&attr, POSIX_SPAWN_SETSID |
                    POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK)) &&
        !(error = posix_spawnattr_setsigdefault(&attr, &defaults)) &&
        !(error = posix_spawnattr_setsigmask(&attr, &mask)) &&
        !(error = posix_spawn_file_actions_addopen(&actions, 0, slave, O_RDWR, 0)) &&
        !(error = posix_spawn_file_actions_adddup2(&actions, 0, 1)) &&
        !(error = posix_spawn_file_actions_adddup2(&actions, 0, 2)) &&
        !(error = posix_spawn_file_actions_addclosefrom_np(&actions, 3)) &&
        !(error = posix_spawn_file_actions_addchdir_np(&actions, home)))
        error = posix_spawn(pid, file, &actions, &attr, argv, envp);

    posix_spawn_file_actions_destroy(&actions);
free_attr:
    posix_spawnattr_destroy(&attr);
free_env:
    free(envp);
    if (!error) {
        *master = fd;
        return 0;
    }
failed:
    close(fd);
    return error;
}

int pty_wait(int fd, int cancel, int writing)
{
    struct pollfd fds[] = {{fd, writing ? POLLOUT : POLLIN, 0}, {cancel, POLLIN, 0}};
    while (poll(fds, 2, -1) < 0)
        if (errno != EINTR) return errno;
    return fds[1].revents ? ECANCELED : 0;
}

void pty_reap(pid_t pid)
{
    // Closing the master sends SIGHUP to the foreground process group. Give
    // interactive shells time to clean up, then reap even if they ignore it.
    for (int attempts = 0; attempts < 20; ++attempts) {
        pid_t result = waitpid(pid, NULL, WNOHANG);
        if (result == pid || (result < 0 && errno != EINTR)) return;
        usleep(10000);
    }
    kill(-pid, SIGKILL);
    while (waitpid(pid, NULL, 0) < 0 && errno == EINTR) {}
}
