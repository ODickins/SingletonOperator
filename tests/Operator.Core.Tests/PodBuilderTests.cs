using FluentAssertions;
using k8s.Models;
using SingletonOperator.Core.Reconciliation;
using static SingletonOperator.Core.Tests.Fixtures;

namespace SingletonOperator.Core.Tests;

public sealed class PodBuilderTests
{
    [Fact]
    public void Pod_name_is_exactly_the_singleton_name_and_never_generated()
    {
        var pod = PodBuilder.Build(Singleton(s => s.Spec.Template.Metadata.Name = "ignored"));

        pod.Metadata.Name.Should().Be(Name);
        pod.Metadata.GenerateName.Should().BeNull();
        pod.Metadata.NamespaceProperty.Should().Be(Ns);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Never")]
    [InlineData("OnFailure")]
    public void RestartPolicy_is_forced_to_Always(string? policy)
    {
        var pod = PodBuilder.Build(Singleton(s => s.Spec.Template.Spec.RestartPolicy = policy));

        pod.Spec.RestartPolicy.Should().Be("Always");
    }

    [Fact]
    public void Pod_has_singleton_label_template_labels_and_controller_reference()
    {
        var pod = PodBuilder.Build(Singleton());

        pod.Metadata.Labels.Should().Contain(SingletonConstants.SingletonLabel, Name).And.Contain("app", "kuma");
        var owner = pod.Metadata.OwnerReferences.Should().ContainSingle().Subject;
        owner.Controller.Should().BeTrue();
        owner.BlockOwnerDeletion.Should().BeTrue();
        owner.Uid.Should().Be(Uid);
    }

    [Fact]
    public void Template_cannot_override_the_singleton_label()
    {
        var pod = PodBuilder.Build(Singleton(s => s.Spec.Template.Metadata.Labels[SingletonConstants.SingletonLabel] = "other"));

        pod.Metadata.Labels[SingletonConstants.SingletonLabel].Should().Be(Name);
    }

    [Fact]
    public void Claim_volume_is_added_and_mounted_in_every_container()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.Containers.Add(new V1Container { Name = "sidecar", Image = "busybox" });

        var pod = PodBuilder.Build(s);

        var volume = pod.Spec.Volumes.Should().ContainSingle(v => v.Name == "data").Subject;
        volume.PersistentVolumeClaim.ClaimName.Should().Be("kuma-data");
        foreach (var c in pod.Spec.Containers)
        {
            c.VolumeMounts.Should().ContainSingle(m => m.Name == "data" && m.MountPath == "/app/data");
            c.VolumeDevices.Should().BeNull();
        }
    }

    [Fact]
    public void Init_containers_get_the_mount_and_keep_their_own_mounts_of_the_volume_elsewhere()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.InitContainers =
        [
            new V1Container { Name = "init", Image = "busybox", VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/seed", SubPath = "seed" }] },
        ];

        var pod = PodBuilder.Build(s);

        pod.Spec.InitContainers.Should().ContainSingle().Which.VolumeMounts.Select(m => (m.Name, m.MountPath, m.SubPath ?? ""))
            .Should().Equal(("data", "/seed", "seed"), ("data", "/app/data", ""));
    }

    [Theory]
    [InlineData("/app/data")]
    [InlineData("/app/data/")]
    public void A_template_mount_or_device_at_the_same_path_is_replaced(string templatePath)
    {
        var s = WithStorage();
        var c = s.Spec.Template.Spec.Containers[0];
        c.VolumeMounts = [new V1VolumeMount { Name = "scratch", MountPath = templatePath }, new V1VolumeMount { Name = "config", MountPath = "/etc/app" }];
        c.VolumeDevices = [new V1VolumeDevice { Name = "raw", DevicePath = templatePath }];

        var built = PodBuilder.Build(s).Spec.Containers[0];

        built.VolumeMounts.Select(m => (m.Name, m.MountPath)).Should().Equal(("config", "/etc/app"), ("data", "/app/data"));
        built.VolumeDevices.Should().BeNull();
    }

    [Theory]
    [InlineData("/app/data")]
    [InlineData("/app/data/")]
    public void A_template_mount_of_the_entrys_own_volume_at_the_path_is_kept_with_its_subPath(string templatePath)
    {
        // A StatefulSet migrated with its mount left in place: the data lives under subPath mysql.
        var s = WithStorage();
        s.Spec.Template.Spec.Containers[0].VolumeMounts =
        [
            new V1VolumeMount { Name = "data", MountPath = templatePath, SubPath = "mysql", MountPropagation = "HostToContainer" },
        ];
        s.Spec.Template.Spec.Containers.Add(new V1Container { Name = "sidecar", Image = "busybox" });

        var pod = PodBuilder.Build(s);

        var kept = pod.Spec.Containers[0].VolumeMounts.Should().ContainSingle().Subject;
        (kept.Name, kept.MountPath, kept.SubPath, kept.MountPropagation).Should().Be(("data", templatePath, "mysql", "HostToContainer"));
        pod.Spec.Containers[1].VolumeMounts.Should().ContainSingle()
            .Which.Should().Match<V1VolumeMount>(m => m.Name == "data" && m.MountPath == "/app/data" && m.SubPath == null,
                "a container without its own mount of the entry still gets the injected one");
    }

    [Fact]
    public void Only_the_first_of_two_own_mounts_that_differ_by_a_trailing_slash_is_kept()
    {
        // The pod API compares mount paths exactly, so both would be accepted: two bind mounts on
        // one directory, the visible one decided by the kubelet's mount order.
        var s = WithStorage();
        s.Spec.Template.Spec.Containers[0].VolumeMounts =
        [
            new V1VolumeMount { Name = "data", MountPath = "/app/data", SubPath = "a" },
            new V1VolumeMount { Name = "data", MountPath = "/app/data/", SubPath = "b" },
        ];

        PodBuilder.Build(s).Spec.Containers[0].VolumeMounts.Select(m => (m.MountPath, m.SubPath))
            .Should().Equal(("/app/data", "a"));
    }

    [Fact]
    public void Only_the_first_of_two_own_devices_that_differ_by_a_trailing_slash_is_kept()
    {
        var s = Singleton(x =>
        {
            var volume = StorageEntry("disk", "10Gi");
            volume.VolumeMode = "Block";
            AddVolume(x, volume, "/dev/xvda");
        });
        s.Spec.Template.Spec.Containers[0].VolumeDevices =
        [
            new V1VolumeDevice { Name = "disk", DevicePath = "/dev/xvda/" },
            new V1VolumeDevice { Name = "disk", DevicePath = "/dev/xvda" },
        ];

        PodBuilder.Build(s).Spec.Containers[0].VolumeDevices.Should().ContainSingle().Which.DevicePath.Should().Be("/dev/xvda/");
    }

    [Fact]
    public void A_read_only_sidecar_mount_of_the_entrys_volume_stays_read_only()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.Containers.Add(new V1Container
        {
            Name = "backup",
            Image = "busybox",
            VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/app/data", ReadOnlyProperty = true }],
        });

        var pod = PodBuilder.Build(s);

        pod.Spec.Containers[0].VolumeMounts.Should().ContainSingle().Which.ReadOnlyProperty.Should().BeNull();
        pod.Spec.Containers[1].VolumeMounts.Should().ContainSingle().Which.ReadOnlyProperty.Should().BeTrue();
    }

    [Fact]
    public void A_template_mount_of_another_volume_at_the_path_is_still_replaced_even_next_to_a_kept_one()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.InitContainers =
        [
            new V1Container { Name = "seed", Image = "busybox", VolumeMounts = [new V1VolumeMount { Name = "scratch", MountPath = "/app/data", SubPath = "x" }] },
        ];
        s.Spec.Template.Spec.Containers[0].VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/app/data", SubPath = "app" }];

        var pod = PodBuilder.Build(s);

        pod.Spec.InitContainers[0].VolumeMounts.Should().ContainSingle()
            .Which.Should().Match<V1VolumeMount>(m => m.Name == "data" && m.MountPath == "/app/data" && m.SubPath == null);
        pod.Spec.Containers[0].VolumeMounts.Should().ContainSingle().Which.SubPath.Should().Be("app");
    }

    [Fact]
    public void A_block_entry_keeps_a_template_device_of_its_own_volume_and_replaces_its_mount()
    {
        var s = Singleton(x =>
        {
            var volume = StorageEntry("disk", "10Gi");
            volume.VolumeMode = "Block";
            AddVolume(x, volume, "/dev/xvda");
        });
        var c = s.Spec.Template.Spec.Containers[0];
        c.VolumeDevices = [new V1VolumeDevice { Name = "disk", DevicePath = "/dev/xvda/" }];
        c.VolumeMounts = [new V1VolumeMount { Name = "disk", MountPath = "/dev/xvda" }];

        var built = PodBuilder.Build(s).Spec.Containers[0];

        built.VolumeDevices.Should().ContainSingle().Which.DevicePath.Should().Be("/dev/xvda/");
        built.VolumeMounts.Should().BeNull("a block volume is never mounted with volumeMounts");
    }

    [Fact]
    public void Hash_changes_with_the_subPath_of_a_kept_mount()
    {
        static SingletonOperator.Core.Entities.V1Singleton WithSubPath(string subPath)
        {
            var s = WithStorage();
            s.Spec.Template.Spec.Containers[0].VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/app/data", SubPath = subPath }];
            return s;
        }

        PodBuilder.TemplateHash(WithSubPath("a")).Should().NotBe(PodBuilder.TemplateHash(WithSubPath("b")));
        PodBuilder.TemplateHash(WithSubPath("a")).Should().NotBe(PodBuilder.TemplateHash(WithStorage()));
    }

    [Fact]
    public void A_block_entry_is_attached_as_a_device_at_mount_path()
    {
        var s = Singleton(x =>
        {
            var volume = StorageEntry("disk", "10Gi");
            volume.VolumeMode = "Block";
            AddVolume(x, volume, "/dev/xvda");
        });
        s.Spec.Template.Spec.InitContainers = [new V1Container { Name = "init", Image = "busybox" }];
        s.Spec.Template.Spec.Containers[0].VolumeMounts = [new V1VolumeMount { Name = "tmp", MountPath = "/dev/xvda" }];

        var pod = PodBuilder.Build(s);

        foreach (var c in pod.Spec.Containers.Concat(pod.Spec.InitContainers))
        {
            c.VolumeDevices.Should().ContainSingle(d => d.Name == "disk" && d.DevicePath == "/dev/xvda");
            c.VolumeMounts.Should().BeNull("a mount at the device path is replaced, and a block volume is never mounted");
        }

        PvcBuilder.Build(s, FirstVolume(s)).Spec.VolumeMode.Should().Be("Block");
    }

    [Fact]
    public void Claim_volume_replaces_a_template_volume_with_the_same_name()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.Volumes = [new V1Volume { Name = "data", EmptyDir = new V1EmptyDirVolumeSource() }];

        var pod = PodBuilder.Build(s);

        pod.Spec.Volumes.Should().ContainSingle().Which.PersistentVolumeClaim.Should().NotBeNull();
        pod.Spec.Containers[0].VolumeMounts.Should().ContainSingle().Which.MountPath.Should().Be("/app/data");
    }

    [Fact]
    public void Claim_name_override_is_used_by_the_pod_volume()
    {
        var s = Singleton(x => AddVolume(x, StorageEntry("data", "2Gi", claimName: "data-web-0"), "/app/data"));

        PodBuilder.Build(s).Spec.Volumes.Should().ContainSingle().Which.PersistentVolumeClaim.ClaimName.Should().Be("data-web-0");
    }

    [Fact]
    public void Build_does_not_mutate_the_singleton()
    {
        var s = WithStorage();

        _ = PodBuilder.Build(s);

        s.Spec.Template.Spec.Volumes.Should().BeNull();
        s.Spec.Template.Spec.RestartPolicy.Should().BeNull();
        s.Spec.Template.Spec.Containers[0].VolumeMounts.Should().BeNull();
    }

    [Fact]
    public void Hash_is_stored_in_annotation_and_stable()
    {
        var a = PodBuilder.Build(Singleton());
        var b = PodBuilder.Build(Singleton());

        a.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation].Should()
            .Be(b.Metadata.Annotations[SingletonConstants.TemplateHashAnnotation])
            .And.Be(PodBuilder.TemplateHash(Singleton()))
            .And.MatchRegex("^[0-9a-f]{20}$");
    }

    [Fact]
    public void Hash_is_pinned()
    {
        // The hash must not change between operator versions: a change would restart every
        // Singleton pod in the cluster on upgrade. If this fails, the hash input changed.
        // The fixture includes quantities and int-or-string ports so a client-library change to
        // their serialisation is caught here, not by every pod restarting on upgrade.
        var s = WithStorage();
        var c = s.Spec.Template.Spec.Containers[0];
        c.Resources = new V1ResourceRequirements
        {
            Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("100m"), ["memory"] = new("128Mi") },
            Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("1"), ["memory"] = new("1Gi") },
        };
        c.Ports = [new V1ContainerPort { Name = "http", ContainerPort = 3001 }];
        c.ReadinessProbe = new V1Probe { HttpGet = new V1HTTPGetAction { Path = "/", Port = "http" } };
        c.LivenessProbe = new V1Probe { TcpSocket = new V1TCPSocketAction { Port = 3001 } };

        PodBuilder.TemplateHash(s).Should().Be("28c09e9f90480b0ccf69");
    }

    [Fact]
    public void Hash_ignores_label_insertion_order()
    {
        var a = Singleton(s => s.Spec.Template.Metadata.Labels = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var b = Singleton(s => s.Spec.Template.Metadata.Labels = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });

        PodBuilder.TemplateHash(a).Should().Be(PodBuilder.TemplateHash(b));
    }

    [Fact]
    public void Hash_changes_with_template()
    {
        var before = PodBuilder.TemplateHash(Singleton());
        var after = PodBuilder.TemplateHash(Singleton(s => s.Spec.Template.Spec.Containers[0].Image = "other"));

        after.Should().NotBe(before);
    }

    [Fact]
    public void Hash_ignores_status_and_metadata_outside_the_template()
    {
        var before = PodBuilder.TemplateHash(Singleton());
        var after = PodBuilder.TemplateHash(Singleton(s =>
        {
            s.Status = new() { Phase = "Running", RestartCount = 5 };
            s.Metadata.Labels = new Dictionary<string, string> { ["team"] = "x" };
            s.Metadata.Generation = 99;
        }));

        after.Should().Be(before);
    }

    [Fact]
    public void Hash_ignores_storage_retention()
    {
        // the retention policy only affects the claim's owner reference, never the pod.
        PodBuilder.TemplateHash(WithStorage(retain: true)).Should().Be(PodBuilder.TemplateHash(WithStorage(retain: false)));
    }

    [Fact]
    public void Hash_ignores_claim_only_storage_settings()
    {
        // Size and class only matter when the claim is created; changing them must not restart the pod.
        var before = PodBuilder.TemplateHash(WithStorage());
        var after = PodBuilder.TemplateHash(Singleton(s =>
        {
            var volume = StorageEntry("data", "20Gi", storageClassName: "fast");
            volume.Labels = new Dictionary<string, string> { ["tier"] = "gold" };
            volume.AccessModes = ["ReadWriteOncePod"];
            AddVolume(s, volume, "/app/data");
            SetRetain(s, retain: false);
        }));

        after.Should().Be(before);
    }

    [Theory]
    [InlineData("ReadWriteOnce")]
    [InlineData("ReadWriteOncePod")]
    public void Hash_does_not_depend_on_access_modes(string mode)
    {
        // A claim-only setting: changing it cannot change the pod, so it does not recreate it.
        var unset = PodBuilder.TemplateHash(WithStorage());
        var explicitMode = PodBuilder.TemplateHash(Singleton(s =>
        {
            var volume = StorageEntry("data", "2Gi");
            volume.AccessModes = [mode];
            AddVolume(s, volume, "/app/data");
        }));

        explicitMode.Should().Be(unset);
    }

    [Fact]
    public void Hash_changes_with_mount_path_volume_name_claim_name_or_volume_mode()
    {
        var before = PodBuilder.TemplateHash(WithStorage());
        var block = StorageEntry("data", "2Gi");
        block.VolumeMode = "Block";
        var filesystem = StorageEntry("data", "2Gi");
        filesystem.VolumeMode = "Filesystem";

        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, block, "/app/data"))).Should().NotBe(before);
        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, filesystem, "/app/data"))).Should().Be(before, "unset and Filesystem inject the same mount");

        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, StorageEntry("data", "2Gi"), "/other"))).Should().NotBe(before);
        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, StorageEntry("state", "2Gi"), "/app/data"))).Should().NotBe(before);
        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, StorageEntry("data", "2Gi", claimName: "data-kuma-0"), "/app/data"))).Should().NotBe(before);
    }

    [Fact]
    public void Template_cannot_spoof_the_hash_annotation()
    {
        var spoofed = Singleton(s => s.Spec.Template.Metadata.Annotations = new Dictionary<string, string>
        {
            [SingletonConstants.TemplateHashAnnotation] = "spoofed",
        });

        PodBuilder.Build(spoofed).Metadata.Annotations[SingletonConstants.TemplateHashAnnotation]
            .Should().NotBe("spoofed").And.Be(PodBuilder.TemplateHash(spoofed));
    }

    [Fact]
    public void Template_without_metadata_or_spec_still_builds()
    {
        var s = Singleton(x => x.Spec.Template = new V1PodTemplateSpec());

        var pod = PodBuilder.Build(s);

        pod.Metadata.Labels.Should().ContainKey(SingletonConstants.SingletonLabel);
        pod.Spec.RestartPolicy.Should().Be("Always");
    }
}
