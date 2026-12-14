/* Raw asus-nb-wmi debugfs DSTS/DEVS access for gpu-helper. */
#include "gpu-helper.h"

#include <linux/magic.h>
#include <sys/mount.h>
#include <sys/statfs.h>

#define WMI_DEBUGFS_DIR "/sys/kernel/debug/asus-nb-wmi"

/* GPU / eGPU ACPI device IDs. Order matches the C# ProbeIds array so wmi-probe
 * output lines line up with the caller's parsing. */
static const unsigned long WMI_GPU_IDS[] = {
    0x00090020UL, /* dGPU disable (ROG/TUF) */
    0x00090120UL, /* dGPU disable (Vivobook/Zenbook) */
    0x00090016UL, /* GPU MUX (ROG/TUF) */
    0x00090026UL, /* GPU MUX (Vivobook) */
    0x00090018UL, /* eGPU connected */
    0x00090019UL, /* eGPU enable */
    0x00120099UL, /* dGPU base TGP */
};
#define WMI_GPU_IDS_N (sizeof(WMI_GPU_IDS) / sizeof(WMI_GPU_IDS[0]))

static int wmi_devid_allowed(unsigned long id)
{
    for (size_t i = 0; i < WMI_GPU_IDS_N; i++)
        if (id == WMI_GPU_IDS[i])
            return 1;
    return 0;
}

static int wmi_write_attr(const char *name, const char *val)
{
    char path[PATH_BUF_SIZE];
    snprintf(path, sizeof(path), "%s/%s", WMI_DEBUGFS_DIR, name);
    int fd = open(path, O_WRONLY);
    if (fd < 0)
    {
        glog(LOG_ERR, "wmi: open %s: %s", path, strerror(errno));
        fprintf(stderr, "wmi: open %s: %s\n", path, strerror(errno));
        return -1;
    }
    ssize_t n = write(fd, val, strlen(val));
    int e = errno;
    close(fd);
    if (n < 0)
    {
        glog(LOG_ERR, "wmi: write %s: %s", path, strerror(e));
        fprintf(stderr, "wmi: write %s: %s\n", path, strerror(e));
        return -1;
    }
    return 0;
}

/* Read a debugfs attr into out (NUL-terminated, trailing newline stripped). */
static int wmi_read_attr(const char *name, char *out, size_t outsz)
{
    char path[PATH_BUF_SIZE];
    snprintf(path, sizeof(path), "%s/%s", WMI_DEBUGFS_DIR, name);
    int fd = open(path, O_RDONLY);
    if (fd < 0)
    {
        glog(LOG_ERR, "wmi: open %s: %s", path, strerror(errno));
        return -1;
    }
    ssize_t n = read(fd, out, outsz - 1);
    int e = errno;
    close(fd);
    if (n < 0)
    {
        glog(LOG_ERR, "wmi: read %s: %s", path, strerror(e));
        return -1;
    }
    out[n] = '\0';
    while (n > 0 && (out[n - 1] == '\n' || out[n - 1] == '\r'))
        out[--n] = '\0';
    return 0;
}

static int wmi_select_devid(unsigned long id)
{
    char idbuf[16];
    snprintf(idbuf, sizeof(idbuf), "0x%08lx", id);
    return wmi_write_attr("dev_id", idbuf);
}

static int wmi_debugfs_ready(void)
{
    struct statfs fs;

    if (statfs("/sys/kernel/debug", &fs) == 0 && fs.f_type == DEBUGFS_MAGIC)
        return 0;

    if (mount("debugfs", "/sys/kernel/debug", "debugfs", 0, NULL) == 0)
        return 0;

    /* Another process may have mounted it between statfs() and mount(). */
    if (errno == EBUSY && statfs("/sys/kernel/debug", &fs) == 0 && fs.f_type == DEBUGFS_MAGIC)
        return 0;

    glog(LOG_ERR, "wmi: mount debugfs: %s", strerror(errno));
    fprintf(stderr, "wmi: mount debugfs: %s\n", strerror(errno));
    return -1;
}

int do_kbd_brightness(int argc, char **argv)
{
    const unsigned long devid = 0x00050021UL;
    char buf[512];

    if ((argc != 3 || strcmp(argv[2], "get") != 0) &&
        (argc != 4 || strcmp(argv[2], "set") != 0))
    {
        fprintf(stderr, "usage: kbd-brightness <get | set 0-3>\n");
        return 1;
    }

    if (wmi_debugfs_ready() != 0)
        return 3;

    if (wmi_select_devid(devid) != 0)
        return 3;

    if (strcmp(argv[2], "get") == 0)
    {
        if (wmi_read_attr("dsts", buf, sizeof(buf)) != 0)
            return 3;
        glog(LOG_INFO, "kbd-brightness get");
        printf("%s\n", buf);
        return 0;
    }

    char *endp;
    long level = strtol(argv[3], &endp, 10);
    if (argv[3][0] == '\0' || *endp != '\0' || level < 0 || level > 3)
    {
        fprintf(stderr, "kbd-brightness: level must be 0-3\n");
        return 1;
    }

    /* ASUS keyboard brightness DEVS uses bit 7 to indicate a write. */
    char ctrlbuf[24];
    snprintf(ctrlbuf, sizeof(ctrlbuf), "%lu", 0x80UL | (unsigned long)level);
    if (wmi_write_attr("ctrl_param", ctrlbuf) != 0 ||
        wmi_read_attr("devs", buf, sizeof(buf)) != 0)
        return 3;

    glog(LOG_INFO, "kbd-brightness set %ld", level);
    printf("%s\n", buf);
    return 0;
}

int do_asus_fan_mode(int argc, char **argv)
{
    if (argc != 4)
    {
        fprintf(stderr, "usage: asus-fan-mode <fan 1-3> <fullspeed | auto>\n");
        return 1;
    }

    char *endp;
    long fan = strtol(argv[2], &endp, 10);
    if (argv[2][0] == '\0' || *endp != '\0' || fan < 1 || fan > 3)
    {
        fprintf(stderr, "asus-fan-mode: fan must be 1-3\n");
        return 1;
    }

    int mode;
    if (strcmp(argv[3], "fullspeed") == 0)
        mode = 0;
    else if (strcmp(argv[3], "auto") == 0)
        mode = 2;
    else
    {
        fprintf(stderr, "asus-fan-mode: mode must be fullspeed or auto\n");
        return 1;
    }

    DIR *hwmon = opendir("/sys/class/hwmon");
    if (!hwmon)
    {
        fprintf(stderr, "asus-fan-mode: cannot open /sys/class/hwmon: %s\n", strerror(errno));
        return 4;
    }

    struct dirent *entry;
    char path[PATH_BUF_SIZE];
    char name[64];
    int result = 4;

    while ((entry = readdir(hwmon)) != NULL)
    {
        if (strncmp(entry->d_name, "hwmon", 5) != 0)
            continue;

        snprintf(path, sizeof(path), "/sys/class/hwmon/%s/name", entry->d_name);
        FILE *name_file = fopen(path, "r");
        if (!name_file)
            continue;
        if (!fgets(name, sizeof(name), name_file))
        {
            fclose(name_file);
            continue;
        }
        fclose(name_file);
        name[strcspn(name, "\r\n")] = '\0';

        if (strcmp(name, "asus") != 0 && strcmp(name, "asus_nb_wmi") != 0)
            continue;

        snprintf(path, sizeof(path), "/sys/class/hwmon/%s/pwm%ld_enable", entry->d_name, fan);
        int fd = open(path, O_WRONLY);
        if (fd < 0)
            continue;

        char value[8];
        int len = snprintf(value, sizeof(value), "%d", mode);
        ssize_t written = write(fd, value, (size_t)len);
        int saved_errno = errno;
        close(fd);
        if (written != len)
        {
            glog(LOG_ERR, "asus-fan-mode: write %s: %s", path, strerror(saved_errno));
            fprintf(stderr, "asus-fan-mode: write %s: %s\n", path, strerror(saved_errno));
            result = 3;
            break;
        }

        glog(LOG_INFO, "asus-fan-mode fan %ld %s", fan, argv[3]);
        printf("fan %ld %s\n", fan, argv[3]);
        result = 0;
        break;
    }

    closedir(hwmon);
    if (result == 4)
        fprintf(stderr, "asus-fan-mode: no ASUS pwm%ld_enable node found\n", fan);
    return result;
}

int do_wmi_dsts(int argc, char **argv)
{
    if (argc != 3)
    {
        fprintf(stderr, "usage: wmi-dsts <devid>\n");
        return 1;
    }
    unsigned long id = strtoul(argv[2], NULL, 0);
    if (!wmi_devid_allowed(id))
    {
        glog(LOG_WARNING, "wmi-dsts: devid not permitted: 0x%08lx", id);
        fprintf(stderr, "wmi-dsts: devid not permitted\n");
        return 1;
    }
    if (wmi_select_devid(id) != 0)
        return 3;
    char buf[512];
    if (wmi_read_attr("dsts", buf, sizeof(buf)) != 0)
        return 3;
    glog(LOG_INFO, "wmi-dsts 0x%08lx", id);
    printf("%s\n", buf);
    return 0;
}

/* Write only the standard charge threshold for one real BAT* power supply.
 * This is a fallback for systems where udev did not grant the desktop user
 * write access to the kernel's charge_control_end_threshold sysfs attribute. */
int do_battery_limit(int argc, char **argv)
{
    if (argc != 5 || strcmp(argv[2], "set") != 0)
    {
        fprintf(stderr, "usage: battery-limit set BAT_NAME 40-100\n");
        return 1;
    }

    const char *name = argv[3];
    if (strncmp(name, "BAT", 3) != 0 || name[3] == '\0' ||
        strspn(name + 3, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-") != strlen(name + 3))
    {
        fprintf(stderr, "battery-limit: invalid battery name\n");
        return 1;
    }

    char *endp;
    long percent = strtol(argv[4], &endp, 10);
    if (argv[4][0] == '\0' || *endp != '\0' || percent < 40 || percent > 100)
    {
        fprintf(stderr, "battery-limit: percentage must be 40-100\n");
        return 1;
    }

    char type_path[PATH_BUF_SIZE];
    char limit_path[PATH_BUF_SIZE];
    if (snprintf(type_path, sizeof(type_path), "/sys/class/power_supply/%s/type", name) >= (int)sizeof(type_path) ||
        snprintf(limit_path, sizeof(limit_path), "/sys/class/power_supply/%s/charge_control_end_threshold", name) >= (int)sizeof(limit_path))
    {
        fprintf(stderr, "battery-limit: path too long\n");
        return 1;
    }

    char type[64];
    FILE *type_file = fopen(type_path, "r");
    if (!type_file || !fgets(type, sizeof(type), type_file))
    {
        if (type_file)
            fclose(type_file);
        fprintf(stderr, "battery-limit: target is not a battery power supply\n");
        return 1;
    }
    fclose(type_file);
    type[strcspn(type, "\r\n")] = '\0';
    if (strcmp(type, "Battery") != 0)
    {
        fprintf(stderr, "battery-limit: target is not a battery power supply\n");
        return 1;
    }

    char value[8];
    snprintf(value, sizeof(value), "%ld", percent);
    int fd = open(limit_path, O_WRONLY);
    if (fd < 0)
    {
        fprintf(stderr, "battery-limit: open %s: %s\n", limit_path, strerror(errno));
        return 1;
    }
    ssize_t written = write(fd, value, strlen(value));
    int saved_errno = errno;
    close(fd);
    if (written != (ssize_t)strlen(value))
    {
        fprintf(stderr, "battery-limit: write %s: %s\n", limit_path,
                written < 0 ? strerror(saved_errno) : "short write");
        return 1;
    }

    glog(LOG_INFO, "battery-limit %s set %ld", name, percent);
    printf("%ld\n", percent);
    return 0;
}

int do_wmi_devs(int argc, char **argv)
{
    if (argc != 4)
    {
        fprintf(stderr, "usage: wmi-devs <devid> <ctrl_param>\n");
        return 1;
    }
    unsigned long id = strtoul(argv[2], NULL, 0);
    if (!wmi_devid_allowed(id))
    {
        glog(LOG_WARNING, "wmi-devs: devid not permitted: 0x%08lx", id);
        fprintf(stderr, "wmi-devs: devid not permitted\n");
        return 1;
    }
    char *endp;
    unsigned long ctrl = strtoul(argv[3], &endp, 0);
    if (*endp != '\0')
    {
        fprintf(stderr, "wmi-devs: ctrl_param not an integer\n");
        return 1;
    }
    if (wmi_select_devid(id) != 0)
        return 3;
    char ctrlbuf[24];
    snprintf(ctrlbuf, sizeof(ctrlbuf), "%lu", ctrl);
    if (wmi_write_attr("ctrl_param", ctrlbuf) != 0)
        return 3;
    char buf[512];
    if (wmi_read_attr("devs", buf, sizeof(buf)) != 0)
        return 3;
    glog(LOG_INFO, "wmi-devs 0x%08lx %lu", id, ctrl);
    printf("%s\n", buf);
    return 0;
}

int do_wmi_probe(void)
{
    char buf[512];
    for (size_t i = 0; i < WMI_GPU_IDS_N; i++)
    {
        if (wmi_select_devid(WMI_GPU_IDS[i]) == 0 && wmi_read_attr("dsts", buf, sizeof(buf)) == 0)
            printf("%s\n", buf);
        else
            printf("\n");
    }
    glog(LOG_INFO, "wmi-probe: %zu ids", WMI_GPU_IDS_N);
    return 0;
}
