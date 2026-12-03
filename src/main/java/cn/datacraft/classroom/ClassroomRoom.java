package cn.datacraft.classroom;

import jakarta.persistence.*;
import java.util.*;

@Entity
@Table(name = "classroom_rooms")
class ClassroomRoom {
    @Id @Column(length = 36) String id;
    @Column(nullable = false, unique = true, length = 60) String name;
    @Column(name = "policy_json", columnDefinition = "TEXT") String policyJson;
    @ElementCollection(fetch = FetchType.EAGER)
    @CollectionTable(name = "classroom_teachers", joinColumns = @JoinColumn(name = "room_id"))
    @Column(name = "username", nullable = false, length = 40)
    Set<String> teachers = new HashSet<>();
}
