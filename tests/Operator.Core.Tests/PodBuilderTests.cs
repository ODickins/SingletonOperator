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
    public void Claim_volume_is_added_and_the_templates_mounts_are_kept_as_written()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.Containers.Add(new V1Container { Name = "sidecar", Image = "busybox" });

        var pod = PodBuilder.Build(s);

        var volume = pod.Spec.Volumes.Should().ContainSingle(v => v.Name == "data").Subject;
        volume.PersistentVolumeClaim.ClaimName.Should().Be("kuma-data");
        pod.Spec.Containers[0].VolumeMounts.Should().ContainSingle(m => m.Name == "data" && m.MountPath == "/app/data");
        // Like a StatefulSet: a container without a volumeMount does not see the claim.
        pod.Spec.Containers[1].VolumeMounts.Should().BeNullOrEmpty();
    }

    [Fact]
    public void Init_containers_mount_the_claim_through_their_own_volumeMounts()
    {
        var s = WithStorage();
        s.Spec.Template.Spec.InitContainers =
        [
            new V1Container { Name = "init", Image = "busybox", VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/seed" }] },
        ];

        var pod = PodBuilder.Build(s);

        pod.Spec.InitContainers.Should().ContainSingle().Which.VolumeMounts
            .Should().ContainSingle(m => m.Name == "data" && m.MountPath == "/seed");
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
        var s = Singleton(x => AddVolume(x, VolumeClaim("data", "2Gi", claimName: "data-web-0"), "/app/data"));

        PodBuilder.Build(s).Spec.Volumes.Should().ContainSingle().Which.PersistentVolumeClaim.ClaimName.Should().Be("data-web-0");
    }

    [Fact]
    public void Build_does_not_mutate_the_singleton()
    {
        var s = WithStorage();

        _ = PodBuilder.Build(s);

        s.Spec.Template.Spec.Volumes.Should().BeNull();
        s.Spec.Template.Spec.RestartPolicy.Should().BeNull();
        s.Spec.Template.Spec.Containers[0].VolumeMounts.Should().ContainSingle();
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

        PodBuilder.TemplateHash(s).Should().Be("9e80d71513c06e9a6fa1");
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
            var volume = VolumeClaim("data", "20Gi", storageClassName: "fast");
            volume.Metadata.Labels = new Dictionary<string, string> { ["tier"] = "gold" };
            volume.Spec.AccessModes = ["ReadWriteOncePod"];
            AddVolume(s, volume, "/app/data");
            SetRetain(s, retain: false);
        }));

        after.Should().Be(before);
    }

    [Fact]
    public void Hash_changes_with_mount_path_volume_name_or_claim_name()
    {
        var before = PodBuilder.TemplateHash(WithStorage());

        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, VolumeClaim("data", "2Gi"), "/other"))).Should().NotBe(before);
        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, VolumeClaim("state", "2Gi"), "/app/data"))).Should().NotBe(before);
        PodBuilder.TemplateHash(Singleton(s => AddVolume(s, VolumeClaim("data", "2Gi", claimName: "data-kuma-0"), "/app/data"))).Should().NotBe(before);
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
